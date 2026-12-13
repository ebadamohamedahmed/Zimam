using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Zimam.Abstractions;

namespace Zimam.Driver.EvertzSyncAco;

public class EvertzSyncAcoDriver : IDeviceDriver
{
    public string DriverType => "Evertz_SPG_ACO";
    public string DeviceId { get; private set; } = string.Empty;

    private string _ip = string.Empty;
    private int _port = 161;
    private string _readCommunity = "public";
    private string _writeCommunity = "private";
    private CancellationTokenSource? _cts;

    // عناوين OID الافتراضية لأجهزة Evertz (1.3.6.1.4.1.6827.*) — يمكن تخصيصها من devices.json عبر "OID_<PARAM>"
    private readonly Dictionary<string, string> _monitorOids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SYS_NAME"]      = "1.3.6.1.2.1.1.5.0",
        ["SYS_UPTIME"]    = "1.3.6.1.2.1.1.3.0",
        ["GENLOCK_STATE"] = "1.3.6.1.4.1.6827.50.323.2.1.1.0",
        ["GPS_LOCK"]      = "1.3.6.1.4.1.6827.50.323.2.2.1.0",
        ["PSU_1_STATUS"]  = "1.3.6.1.4.1.6827.50.323.3.1.1.0",
        ["PSU_2_STATUS"]  = "1.3.6.1.4.1.6827.50.323.3.1.2.0",
        ["ACO_ACTIVE_CH"] = "1.3.6.1.4.1.6827.50.324.2.1.1.0",
        ["ACO_MODE"]      = "1.3.6.1.4.1.6827.50.324.2.1.2.0"
    };

    private readonly Dictionary<string, string> _controlOids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ACO_SELECT"] = "1.3.6.1.4.1.6827.50.324.2.1.1.0",
        ["ACO_MODE"]   = "1.3.6.1.4.1.6827.50.324.2.1.2.0"
    };

    public event Func<DeviceParameter, Task>? OnStateChanged;

    public void Initialize(DeviceConfig config)
    {
        DeviceId = config.DeviceId;
        _ip = config.IpAddress;
        _port = config.Port > 0 ? config.Port : 161;

        if (config.Settings.TryGetValue("ReadCommunity", out var rc) && !string.IsNullOrWhiteSpace(rc))
            _readCommunity = rc;
        if (config.Settings.TryGetValue("WriteCommunity", out var wc) && !string.IsNullOrWhiteSpace(wc))
            _writeCommunity = wc;

        foreach (var kv in config.Settings)
        {
            if (kv.Key.StartsWith("OID_", StringComparison.OrdinalIgnoreCase))
            {
                var paramKey = kv.Key[4..].ToUpper();
                _monitorOids[paramKey] = kv.Value;
                if (paramKey is "ACO_SELECT" or "ACO_MODE")
                    _controlOids[paramKey] = kv.Value;
            }
        }
    }

    public Task ConnectAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task DisconnectAsync()
    {
        _cts?.Cancel();
        await EmitAsync("CONNECTION", "OFFLINE", ParamCategory.Monitor, AlarmLevel.Critical);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync();
            }
            catch
            {
                await EmitAsync("CONNECTION", "OFFLINE", ParamCategory.Monitor, AlarmLevel.Critical);
            }

            if (!ct.IsCancellationRequested)
                await Task.Delay(2500, ct).ContinueWith(_ => { });
        }
    }

    private async Task PollOnceAsync()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(_ip), _port);
        var sysVars = new List<Variable> { new(new ObjectIdentifier("1.3.6.1.2.1.1.5.0")) };

        var sysResp = await Messenger.GetAsync(VersionCode.V2, endpoint, new OctetString(_readCommunity), sysVars)
            .WaitAsync(TimeSpan.FromMilliseconds(1500));

        await EmitAsync("CONNECTION", "ONLINE", ParamCategory.Monitor, AlarmLevel.Normal);
        if (sysResp.Count > 0)
            await EmitAsync("SYS_NAME", sysResp[0].Data.ToString(), ParamCategory.Monitor);

        foreach (var kv in _monitorOids.Where(k => k.Key != "SYS_NAME"))
        {
            try
            {
                var resp = await Messenger.GetAsync(
                    VersionCode.V2,
                    endpoint,
                    new OctetString(_readCommunity),
                    new List<Variable> { new(new ObjectIdentifier(kv.Value)) }
                ).WaitAsync(TimeSpan.FromMilliseconds(800));

                if (resp.Count > 0)
                {
                    var raw = resp[0].Data.ToString();
                    if (raw.Contains("NoSuch", StringComparison.OrdinalIgnoreCase)) continue;

                    var (formatted, alarm) = InterpretValue(kv.Key, raw);
                    await EmitAsync(kv.Key, formatted, ParamCategory.Monitor, alarm);
                }
            }
            catch { }
        }
    }

    private static (string Value, AlarmLevel Alarm) InterpretValue(string paramId, string raw)
    {
        if (paramId == "ACO_ACTIVE_CH")
        {
            return raw switch
            {
                "1" => ("PATH A (Primary)", AlarmLevel.Normal),
                "2" => ("PATH B (Backup)", AlarmLevel.Warning),
                _   => (raw, AlarmLevel.Normal)
            };
        }
        if (paramId == "ACO_MODE")
        {
            return raw switch
            {
                "1" => ("AUTO", AlarmLevel.Normal),
                "2" => ("MANUAL", AlarmLevel.Warning),
                _   => (raw, AlarmLevel.Normal)
            };
        }
        if (paramId.Contains("PSU") || paramId.Contains("LOCK"))
        {
            var isFault = raw is "0" or "2" || raw.Contains("FAIL", StringComparison.OrdinalIgnoreCase) || raw.Contains("UNLOCK", StringComparison.OrdinalIgnoreCase);
            return (isFault ? $"FAULT ({raw})" : $"OK ({raw})", isFault ? AlarmLevel.Critical : AlarmLevel.Normal);
        }
        return (raw, AlarmLevel.Normal);
    }

    public async Task SetParameterAsync(string paramId, string value)
    {
        if (!_controlOids.TryGetValue(paramId, out var oid)) return;
        if (!int.TryParse(value, out var intVal)) return;

        var endpoint = new IPEndPoint(IPAddress.Parse(_ip), _port);
        await Messenger.SetAsync(
            VersionCode.V2,
            endpoint,
            new OctetString(_writeCommunity),
            new List<Variable> { new(new ObjectIdentifier(oid), new Integer32(intVal)) }
        ).WaitAsync(TimeSpan.FromMilliseconds(1500));

        await PollOnceAsync();
    }

    public async Task<ManagementResult> ExecuteManagementAsync(string action, Dictionary<string, string> args)
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(_ip), _port);

        switch (action.ToUpper())
        {
            case "POLL_NOW":
                await PollOnceAsync();
                return new ManagementResult(true, "SNMP poll completed.");

            case "SNMP_GET":
                var getOid = args.GetValueOrDefault("oid", "1.3.6.1.2.1.1.1.0");
                var resp = await Messenger.GetAsync(
                    VersionCode.V2, endpoint, new OctetString(_readCommunity),
                    new List<Variable> { new(new ObjectIdentifier(getOid)) }
                ).WaitAsync(TimeSpan.FromMilliseconds(2000));
                var val = resp.FirstOrDefault()?.Data.ToString() ?? "No response";
                await EmitAsync("LAST_SNMP_RX", $"{getOid} = {val}", ParamCategory.Management);
                return new ManagementResult(true, $"{getOid} => {val}");

            case "SNMP_WALK":
                var rootOid = args.GetValueOrDefault("oid", "1.3.6.1.4.1.6827");
                var results = new List<Variable>();
                await Messenger.WalkAsync(
                    VersionCode.V2, endpoint, new OctetString(_readCommunity),
                    new ObjectIdentifier(rootOid), results, WalkMode.WithinSubtree
                ).WaitAsync(TimeSpan.FromSeconds(5));

                var preview = results.Take(15).Select(v => $"{v.Id} = {v.Data}").ToList();
                await EmitAsync("SNMP_WALK_COUNT", $"{results.Count} OIDs under {rootOid}", ParamCategory.Management);
                return new ManagementResult(true, $"Found {results.Count} OIDs under {rootOid}.", preview);

            default:
                return new ManagementResult(false, $"Unknown management action: {action}");
        }
    }

    private async Task EmitAsync(string paramId, string value, ParamCategory cat = ParamCategory.Control, AlarmLevel alarm = AlarmLevel.Normal)
    {
        if (OnStateChanged != null)
            await OnStateChanged.Invoke(new DeviceParameter(DeviceId, paramId, value, DateTime.UtcNow, cat, alarm));
    }
}
