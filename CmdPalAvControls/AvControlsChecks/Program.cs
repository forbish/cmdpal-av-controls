using System;

switch (args)
{
    case []:
        await Checks.RunDeviceChecksAsync();
        await Checks.RunDockChecksAsync();
        Console.WriteLine("Camera, audio endpoint, Dock order, details, and update checks passed.");
        break;
    case ["--watch-dock"]:
        await Checks.WatchDockAsync();
        break;
    case ["--verify-mic-switch", var alternateName]:
        await Checks.VerifyMicSwitchAsync(alternateName);
        break;
    case ["--once"]:
    case ["--probe"]:
    case ["--devices"]:
    case ["--devices", "--probe"]:
        await Checks.ProbeAsync(detailed: args[0] == "--devices", repeat: args[^1] == "--probe");
        break;
    default:
        Console.Error.WriteLine("Usage: AvControlsChecks [--once | --probe | --devices [--probe] | --watch-dock | --verify-mic-switch <name>]");
        return 2;
}

return 0;
