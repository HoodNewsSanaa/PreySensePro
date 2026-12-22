using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.ServiceProcess;

namespace PreySense.Core.Services;

/// <summary>Starts services PreySense stopped earlier, and reports the ones that still have to be started.</summary>
internal static class ServiceRestart
{
    private const int ErrorServiceDisabled = 1058;
    private const int ErrorServiceDoesNotExist = 1060;

    /// <summary>
    /// Asks Windows to start each service (running ones are left alone) without waiting for it. Returns the ones that
    /// could not be started, so the caller keeps them recorded and tries again later.
    /// </summary>
    public static List<string> Start(IEnumerable<string> names, string logPrefix, Action<string>? start = null)
    {
        var failed = new List<string>();
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            try
            {
                if (start is not null) start(name);
                else if (!StartIfStopped(name)) continue;
                AppLogger.Log($"{logPrefix} Started service {name} again.");
            }
            catch (Exception ex)
            {
                bool retry = IsWorthRetrying(ex);
                if (retry) failed.Add(name);
                AppLogger.Error($"{logPrefix} Could not start service {name}"
                    + $"{(retry ? "; trying again later" : "")}: {(ex.InnerException ?? ex).Message}");
            }
        }
        return failed;
    }

    /// <summary>A service that was removed or disabled since can't be started; anything else may work next time.</summary>
    internal static bool IsWorthRetrying(Exception ex) =>
        (ex as Win32Exception ?? ex.InnerException as Win32Exception)?.NativeErrorCode
            is not (ErrorServiceDisabled or ErrorServiceDoesNotExist);

    private static bool StartIfStopped(string name)
    {
        using var service = new ServiceController(name);
        if (service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return false;
        service.Start();
        return true;
    }
}
