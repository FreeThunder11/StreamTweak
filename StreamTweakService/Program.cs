using System.Text.Json;
using StreamTweak;
using StreamTweakService;

if (args.Any(a => string.Equals(a, "--provision-virtual-mic", StringComparison.OrdinalIgnoreCase)))
{
    bool allowVbCable = args.Any(a => string.Equals(a, "--allow-vbcable", StringComparison.OrdinalIgnoreCase));
    bool forceVbCable = args.Any(a => string.Equals(a, "--force-vbcable", StringComparison.OrdinalIgnoreCase));
    ServiceLog.Write($"VirtualMic: CLI provisioning started (allowVbCable={allowVbCable}, forceVbCable={forceVbCable})");

    using var mutex = new Mutex(initiallyOwned: false, @"Global\FoggyBytes.StreamTweak.VirtualMicProvision");
    bool hasMutex = false;
    VirtualMicProvisionResult result;
    try
    {
        try
        {
            hasMutex = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            hasMutex = true;
        }

        if (!hasMutex)
        {
            result = new VirtualMicProvisionResult(
                VirtualMicProvisionStatus.Failed,
                "Virtual microphone setup is already running.");
        }
        else
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var provisioner = new VirtualMicProvisioner(
                new WasapiMicBackend(ServiceLog.Write),
                new WindowsVirtualMicPlatform(ServiceLog.Write),
                ServiceLog.Write);
            result = await provisioner.ProvisionAsync(allowVbCable, cts.Token, forceVbCable);
        }
    }
    catch (Exception ex)
    {
        result = new VirtualMicProvisionResult(
            VirtualMicProvisionStatus.Failed,
            $"Unexpected provisioning error: {ex.Message}");
    }
    finally
    {
        if (hasMutex)
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    string json = JsonSerializer.Serialize(new
    {
        status = result.Status.ToString(),
        exitCode = result.ExitCode,
        device = result.DeviceName,
        reason = result.Reason,
    });
    ServiceLog.Write($"VirtualMic: CLI provisioning finished: {json}");
    Console.WriteLine(json);
    Environment.ExitCode = result.ExitCode;
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "StreamTweakService");
builder.Services.AddSingleton<GpuPowerMonitor>();
// Controllers off with the PC (10.3.0): the suspend callback, and the pipe's Xbox verbs.
builder.Services.AddSingleton<IXboxGipControl, XboxGip>();
builder.Services.AddSingleton<XboxControllerPower>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<XboxControllerPower>());
builder.Services.AddHostedService<PipeWorker>();

var host = builder.Build();
host.Run();
