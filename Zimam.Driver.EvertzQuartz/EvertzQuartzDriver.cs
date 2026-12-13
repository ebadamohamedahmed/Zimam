using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Zimam.Abstractions;

namespace Zimam.Driver.EvertzQuartz;

/// <summary>
/// Evertz / Quartz ASCII router protocol driver (EQX, EQT, NEXX, Xenon, SC-1000 ...).
///
/// State published to the host:
///   CONNECTION          ONLINE / OFFLINE
///   DEST_{d}_{L}        source number currently routed to destination d on level letter L
///   LOCK_{d}            LOCKED / UNLOCKED (only as reported by this driver's own commands)
///   CONFIG              JSON of QuartzRouterConfig (sizes, levels, names)
///   LAST_TX / LAST_RX / LAST_ERROR
///
/// Hardware commands (blocked by the host while Safe Mode is on):
///   SetParameter ROUTE "VA:12,5" → .SVA12,5      SetParameter DEST_12 "5" → .S{all levels}12,5
///   Management LOCK / UNLOCK / SALVO / RAW
/// Read-only queries (allowed in Safe Mode): QUERY_DEST, QUERY_ALL, READ_NAMES, GET_CONFIG
/// Local configuration (allowed in Safe Mode, never touches the router):
///   SET_LAYOUT, SET_NAME, SET_NAMES, IMPORT_QRS, EXPORT_CONFIG
/// </summary>
public class EvertzQuartzDriver : IDeviceDriver
{
    public string DriverType => "Evertz_Quartz";
    public string DeviceId { get; private set; } = string.Empty;

    private string _ip = string.Empty;
    private int _port = 4000; // Evertz default for Quartz-over-IP on many frames; can be 23 — check the frame's port setup
    private TcpClient? _client;
    private StreamWriter? _writer;
    private StreamReader? _reader;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _cfgLock = new();

    private QuartzRouterConfig _cfg = new();
    private string _cfgPath = string.Empty;

    // Interrogate pacing: keep bursts gentle so we do not flood older SC-1000 / serial gateways.
    private const int QueryPacingMs = 15;

    // Crosspoint feedback: ".UV12,5"  ".AV1,4"  ".UVAB001,012"
    private static readonly Regex RouteRegex = new(@"^\.[AU]([A-Z]+)(\d+),(\d+)$", RegexOptions.Compiled);
    // Name feedback (format varies by controller firmware): ".RAD12,EVS-1" / ".RAS3,CAM3"
    private static readonly Regex NameRegex = new(@"^\.RA([SD])(\d+),(.*)$", RegexOptions.Compiled);

    public event Func<DeviceParameter, Task>? OnStateChanged;

    public void Initialize(DeviceConfig config)
    {
        DeviceId = config.DeviceId;
        _ip = config.IpAddress;
        _port = config.Port > 0 ? config.Port : 4000;

        var safeId = string.Concat(DeviceId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        _cfgPath = Path.Combine(AppContext.BaseDirectory, $"quartz_{safeId}.json");
        _cfg = QuartzRouterConfig.Load(_cfgPath);

        // Optional overrides from devices.json Settings (applied only if the names file did not exist yet)
        if (!File.Exists(_cfgPath))
        {
            if (config.Settings.TryGetValue("Sources", out var s) && int.TryParse(s, out var si)) _cfg.Sources = si;
            if (config.Settings.TryGetValue("Destinations", out var d) && int.TryParse(d, out var di)) _cfg.Destinations = di;
            if (config.Settings.TryGetValue("Levels", out var l)) _cfg.Levels = l;
            _cfg.Sanitize();
        }
    }

    public Task ConnectAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = EmitConfigAsync();
        _ = Task.Run(() => MaintainConnectionAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task DisconnectAsync()
    {
        _cts?.Cancel();
        CloseSocket();
        await EmitAsync("CONNECTION", "OFFLINE", ParamCategory.Monitor, AlarmLevel.Critical);
    }

    private void CloseSocket()
    {
        _writer = null;
        _reader = null;
        try { _client?.Close(); } catch { }
        _client?.Dispose();
        _client = null;
    }

    // ───────────────────────── Connection ─────────────────────────

    private async Task MaintainConnectionAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                _client = new TcpClient { NoDelay = true };
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await _client.ConnectAsync(_ip, _port, connectTimeout.Token);
                }
                var stream = _client.GetStream();
                // Quartz ASCII protocol: every message starts with '.' and ends with CR
                _writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r" };
                _reader = new StreamReader(stream, Encoding.ASCII);

                await EmitAsync("CONNECTION", "ONLINE", ParamCategory.Monitor, AlarmLevel.Normal);

                _ = KeepAliveLoopAsync(sessionCts.Token);
                _ = InterrogateAllAsync(sessionCts.Token); // full tally sync on every (re)connect

                await ReadLoopAsync(sessionCts.Token);
                // ReadLoop returned normally → router closed the socket
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { /* fall through to offline + retry */ }

            sessionCts.Cancel();
            CloseSocket();
            await EmitAsync("CONNECTION", "OFFLINE", ParamCategory.Monitor, AlarmLevel.Critical);
            if (!ct.IsCancellationRequested)
                await Task.Delay(3000, ct).ContinueWith(_ => { });
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new char[4096];
        var sb = new StringBuilder();

        while (_reader != null && !ct.IsCancellationRequested)
        {
            var count = await _reader.ReadAsync(buffer, ct);
            if (count == 0) return;

            for (int i = 0; i < count; i++)
            {
                char c = buffer[i];
                if (c == '\r' || c == '\n')
                {
                    var line = sb.ToString().Trim();
                    sb.Clear();
                    if (line.Length > 0) await ProcessLineAsync(line);
                }
                else if (sb.Length < 512) sb.Append(c); // guard against a garbage stream with no CR
            }
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(15000, ct).ContinueWith(_ => { });
            if (!ct.IsCancellationRequested) await SendRawAsync(".#01", echo: false);
        }
    }

    private async Task InterrogateAllAsync(CancellationToken ct)
    {
        int dests; string levels;
        lock (_cfgLock) { dests = _cfg.Destinations; levels = _cfg.Levels; }

        foreach (var lv in levels)
        {
            for (int d = 1; d <= dests && !ct.IsCancellationRequested; d++)
            {
                if (!await SendRawAsync($".I{lv}{d}", echo: false)) return;
                await Task.Delay(QueryPacingMs, ct).ContinueWith(_ => { });
            }
        }
    }

    // ───────────────────────── Receive ─────────────────────────

    private async Task ProcessLineAsync(string line)
    {
        if (line.StartsWith(".E"))
        {
            await EmitAsync("LAST_ERROR", line, ParamCategory.Monitor, AlarmLevel.Warning);
            return;
        }

        var m = RouteRegex.Match(line);
        if (m.Success)
        {
            // Split multi-level updates (".UVA1,5") into one tally per level letter, normalise "001" → "1"
            if (!int.TryParse(m.Groups[2].Value, out var dest) || !int.TryParse(m.Groups[3].Value, out var src)) return;
            foreach (var lv in m.Groups[1].Value)
                await EmitAsync($"DEST_{dest}_{lv}", src.ToString(), ParamCategory.Monitor);
            return;
        }

        var n = NameRegex.Match(line);
        if (n.Success && int.TryParse(n.Groups[2].Value, out var idx))
        {
            var isSrc = n.Groups[1].Value == "S";
            var name = n.Groups[3].Value.Trim();
            bool changed;
            lock (_cfgLock) changed = SetNameLocked(isSrc, idx, name);
            if (changed) { SaveConfigQuiet(); await EmitConfigAsync(); }
            return;
        }

        // Acks (".A"), ping replies and anything unknown are only shown in the monitor
        await EmitAsync("LAST_RX", line, ParamCategory.Monitor);
    }

    // ───────────────────────── Control (hardware) ─────────────────────────

    /// <summary>
    /// ROUTE  "V:12,5" / "VA:12,5" / "12,5"(all configured levels)
    /// DEST_12 "5"  → all configured levels
    /// </summary>
    public async Task SetParameterAsync(string paramId, string value)
    {
        string levels; int dest, src;

        if (paramId.Equals("ROUTE", StringComparison.OrdinalIgnoreCase))
        {
            var parts = value.Split(':', 2);
            levels = parts.Length == 2 ? parts[0] : AllLevels();
            var pair = (parts.Length == 2 ? parts[1] : parts[0]).Split(',');
            if (pair.Length != 2 || !int.TryParse(pair[0], out dest) || !int.TryParse(pair[1], out src)) return;
        }
        else if (paramId.StartsWith("DEST_", StringComparison.OrdinalIgnoreCase))
        {
            levels = AllLevels();
            if (!int.TryParse(paramId[5..], out dest) || !int.TryParse(value, out src)) return;
        }
        else return;

        var check = ValidateRoute(levels, dest, src, out var lv);
        if (check != null) { await EmitAsync("LAST_ERROR", check, ParamCategory.Monitor, AlarmLevel.Warning); return; }

        await SendRawAsync($".S{lv}{dest},{src}");
    }

    private string AllLevels() { lock (_cfgLock) return _cfg.Levels; }

    private string? ValidateRoute(string levels, int dest, int src, out string normalized)
    {
        lock (_cfgLock)
        {
            normalized = QuartzRouterConfig.Normalize(levels);
            var bad = normalized.Where(c => !_cfg.Levels.Contains(c)).ToArray();
            if (bad.Length > 0) return $"Level '{new string(bad)}' is not configured on this router ({_cfg.Levels}).";
            if (dest < 1 || dest > _cfg.Destinations) return $"Destination {dest} is outside 1–{_cfg.Destinations}.";
            if (src < 1 || src > _cfg.Sources) return $"Source {src} is outside 1–{_cfg.Sources}.";
            return null;
        }
    }

    // ───────────────────────── Management ─────────────────────────

    public async Task<ManagementResult> ExecuteManagementAsync(string action, Dictionary<string, string> args)
    {
        switch (action.ToUpperInvariant())
        {
            // ---- Local configuration (no router traffic) ----
            case "GET_CONFIG":
            case "EXPORT_CONFIG":
                lock (_cfgLock) return new ManagementResult(true, "Router configuration.", _cfg.ToJson());

            case "SET_LAYOUT":
                return await SetLayoutAsync(args);

            case "SET_NAME":
            {
                var kind = args.GetValueOrDefault("kind", "");
                if (!int.TryParse(args.GetValueOrDefault("index", ""), out var idx))
                    return new ManagementResult(false, "Index is required.");
                var name = args.GetValueOrDefault("name", "");
                bool ok;
                lock (_cfgLock) ok = SetNameLocked(kind.Equals("source", StringComparison.OrdinalIgnoreCase), idx, name);
                if (!ok) return new ManagementResult(false, $"{kind} {idx} is out of range or unchanged.");
                SaveConfigQuiet();
                await EmitConfigAsync();
                return new ManagementResult(true, $"{kind} {idx} renamed to '{name.Trim()}'.");
            }

            case "SET_NAMES":
                return await SetNamesBulkAsync(args);

            case "IMPORT_QRS":
                return await ImportQrsAsync(args);

            // ---- Read-only router queries ----
            case "QUERY_DEST":
            {
                if (_writer == null) return Offline();
                var qLevel = QuartzRouterConfig.Normalize(args.GetValueOrDefault("level", AllLevels()));
                if (!int.TryParse(args.GetValueOrDefault("dest", "1"), out var qDest)) return new ManagementResult(false, "Bad destination.");
                foreach (var lv in qLevel) await SendRawAsync($".I{lv}{qDest}");
                return new ManagementResult(true, $"Queried destination {qDest} on level {qLevel}.");
            }

            case "QUERY_ALL":
                if (_writer == null) return Offline();
                _ = InterrogateAllAsync(_cts?.Token ?? CancellationToken.None);
                return new ManagementResult(true, "Interrogating all destinations on all levels...");

            case "READ_NAMES":
            {
                // NOTE: verify .RS/.RD against your controller's Quartz protocol revision before relying on it.
                if (_writer == null) return Offline();
                int s, d; lock (_cfgLock) { s = _cfg.Sources; d = _cfg.Destinations; }
                _ = Task.Run(async () =>
                {
                    for (int i = 1; i <= s; i++) { if (!await SendRawAsync($".RS{i}", echo: false)) return; await Task.Delay(QueryPacingMs); }
                    for (int i = 1; i <= d; i++) { if (!await SendRawAsync($".RD{i}", echo: false)) return; await Task.Delay(QueryPacingMs); }
                });
                return new ManagementResult(true, $"Requested {s} source and {d} destination names from the router.");
            }

            // ---- Hardware-changing commands ----
            case "SALVO":
            {
                if (_writer == null) return Offline();
                if (!int.TryParse(args.GetValueOrDefault("salvo", ""), out var salvo) || salvo < 1)
                    return new ManagementResult(false, "Bad salvo number.");
                await SendRawAsync($".F{salvo}");
                return new ManagementResult(true, $"Fired salvo {salvo} (.F{salvo}).");
            }

            case "LOCK":
            case "UNLOCK":
            {
                // NOTE: lock syntax differs between Quartz controller revisions — verify on your frame first.
                if (_writer == null) return Offline();
                if (!int.TryParse(args.GetValueOrDefault("dest", ""), out var ld) || ld < 1)
                    return new ManagementResult(false, "Bad destination.");
                var on = action.Equals("LOCK", StringComparison.OrdinalIgnoreCase);
                await SendRawAsync($".L{ld},{(on ? 1 : 0)}");
                await EmitAsync($"LOCK_{ld}", on ? "LOCKED" : "UNLOCKED", ParamCategory.Monitor, on ? AlarmLevel.Warning : AlarmLevel.Normal);
                return new ManagementResult(true, $"{(on ? "Locked" : "Unlocked")} destination {ld}.");
            }

            case "RAW":
            {
                if (_writer == null) return Offline();
                var cmd = args.GetValueOrDefault("command", "").Trim();
                if (cmd.Length == 0) return new ManagementResult(false, "Empty command.");
                if (!cmd.StartsWith('.')) return new ManagementResult(false, "Quartz commands start with '.'");
                if (cmd.Contains('\r') || cmd.Contains('\n')) return new ManagementResult(false, "One command per send.");
                await SendRawAsync(cmd);
                return new ManagementResult(true, $"Sent: {cmd}");
            }

            default:
                return new ManagementResult(false, $"Unknown management action: {action}");
        }
    }

    private static ManagementResult Offline() => new(false, "Router is offline.");

    private async Task<ManagementResult> SetLayoutAsync(Dictionary<string, string> args)
    {
        lock (_cfgLock)
        {
            if (args.TryGetValue("sources", out var s) && int.TryParse(s, out var si)) _cfg.Sources = si;
            if (args.TryGetValue("destinations", out var d) && int.TryParse(d, out var di)) _cfg.Destinations = di;
            if (args.TryGetValue("levels", out var l) && !string.IsNullOrWhiteSpace(l)) _cfg.Levels = l;
            foreach (var kv in args.Where(a => a.Key.StartsWith("levelName_", StringComparison.OrdinalIgnoreCase)))
                _cfg.LevelNames[kv.Key[10..].ToUpperInvariant()] = kv.Value.Trim();
            _cfg.Sanitize();
        }
        SaveConfigQuiet();
        await EmitConfigAsync();
        if (_writer != null) _ = InterrogateAllAsync(_cts?.Token ?? CancellationToken.None);
        lock (_cfgLock)
            return new ManagementResult(true, $"Layout saved: {_cfg.Sources}×{_cfg.Destinations}, levels {_cfg.Levels}.", _cfg.ToJson());
    }

    /// <summary>args: kind=source|destination, names = newline-separated list starting at index 1.</summary>
    private async Task<ManagementResult> SetNamesBulkAsync(Dictionary<string, string> args)
    {
        var isSrc = args.GetValueOrDefault("kind", "").Equals("source", StringComparison.OrdinalIgnoreCase);
        var lines = args.GetValueOrDefault("names", "").Replace("\r", "").Split('\n');
        lock (_cfgLock)
        {
            var list = isSrc ? _cfg.SourceNames : _cfg.DestinationNames;
            for (int i = 0; i < list.Count; i++) list[i] = i < lines.Length ? lines[i].Trim() : string.Empty;
        }
        SaveConfigQuiet();
        await EmitConfigAsync();
        return new ManagementResult(true, $"Saved {(isSrc ? "source" : "destination")} names.");
    }

    private async Task<ManagementResult> ImportQrsAsync(Dictionary<string, string> args)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(args.GetValueOrDefault("data", "")); }
        catch { return new ManagementResult(false, "File data is not valid base64."); }
        if (bytes.Length == 0 || bytes.Length > 5_000_000) return new ManagementResult(false, "Empty or oversized file.");

        QrsImporter.QrsResult r;
        try { r = QrsImporter.Parse(bytes); }
        catch (Exception ex) { return new ManagementResult(false, $"Import failed: {ex.Message}"); }

        var file = Path.GetFileName(args.GetValueOrDefault("fileName", "router.qrs"));
        lock (_cfgLock)
        {
            if (r.Sources.Count > 0) { _cfg.Sources = r.Sources.Count; _cfg.SourceNames = r.Sources; }
            if (r.Destinations.Count > 0) { _cfg.Destinations = r.Destinations.Count; _cfg.DestinationNames = r.Destinations; }
            if (!string.IsNullOrEmpty(r.LevelName))
            {
                var first = _cfg.Levels.Length > 0 ? _cfg.Levels[0].ToString() : "V";
                _cfg.LevelNames[first] = r.LevelName;
            }
            _cfg.ImportedFrom = $"{file} ({r.FrameModel ?? "unknown frame"}) {DateTime.Now:yyyy-MM-dd HH:mm}";
            _cfg.Sanitize();
        }
        SaveConfigQuiet();
        await EmitConfigAsync();
        if (_writer != null) _ = InterrogateAllAsync(_cts?.Token ?? CancellationToken.None);

        lock (_cfgLock)
            return new ManagementResult(true,
                $"Imported {r.Sources.Count} sources and {r.Destinations.Count} destinations from {file} ({r.FrameModel ?? "?"}, level {r.LevelName ?? "?"}). Level letters were left as '{_cfg.Levels}' — confirm they match the controller.",
                _cfg.ToJson());
    }

    private bool SetNameLocked(bool isSrc, int index, string name)
    {
        var list = isSrc ? _cfg.SourceNames : _cfg.DestinationNames;
        if (index < 1 || index > list.Count) return false;
        name = (name ?? string.Empty).Trim();
        if (name.Length > 32) name = name[..32];
        if (list[index - 1] == name) return false;
        list[index - 1] = name;
        return true;
    }

    private void SaveConfigQuiet()
    {
        try { lock (_cfgLock) _cfg.Save(_cfgPath); }
        catch (Exception ex) { _ = EmitAsync("LAST_ERROR", $"Could not save names file: {ex.Message}", ParamCategory.Monitor, AlarmLevel.Warning); }
    }

    private Task EmitConfigAsync()
    {
        string json;
        lock (_cfgLock) json = _cfg.ToJson();
        return EmitAsync("CONFIG", json, ParamCategory.Management);
    }

    // ───────────────────────── Transmit ─────────────────────────

    /// <summary>Thread-safe single-line send. Returns false when offline or the socket failed.</summary>
    private async Task<bool> SendRawAsync(string command, bool echo = true)
    {
        await _sendLock.WaitAsync();
        try
        {
            var w = _writer;
            if (w == null) return false;
            await w.WriteLineAsync(command);
        }
        catch
        {
            // Socket died mid-write: the read loop will notice and reconnect.
            return false;
        }
        finally { _sendLock.Release(); }

        if (echo) await EmitAsync("LAST_TX", command, ParamCategory.Management);
        return true;
    }

    private async Task EmitAsync(string paramId, string value, ParamCategory cat = ParamCategory.Control, AlarmLevel alarm = AlarmLevel.Normal)
    {
        var handler = OnStateChanged;
        if (handler == null) return;
        try { await handler.Invoke(new DeviceParameter(DeviceId, paramId, value, DateTime.UtcNow, cat, alarm)); }
        catch { /* a UI broadcast failure must never kill the router connection */ }
    }
}
