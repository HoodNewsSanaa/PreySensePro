using System;
using System.Diagnostics;
using System.Text;

namespace PreySense.Mode;

/// <summary>
/// Switches the Bluetooth radio as Windows' own Bluetooth toggle does (Windows.Devices.Radios). PreySense has no
/// Windows Runtime access, so a hidden Windows PowerShell does it; nothing is downloaded or installed.
/// </summary>
public static class BluetoothRadio
{
    public enum Result { TurnedOff, TurnedOn, InUse, AlreadyOff, AlreadyOn, NoRadio, Failed }

    private const string Prelude = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
        function Await($op, [Type]$t) { $task = $asTask.MakeGenericMethod($t).Invoke($null, @($op)); [void]$task.Wait(15000); $task.Result }
        [void][Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime]
        if ((Await ([Windows.Devices.Radios.Radio]::RequestAccessAsync()) ([Windows.Devices.Radios.RadioAccessStatus])) -ne 'Allowed') { 'Failed'; exit }
        $radio = (Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])) | Where-Object { $_.Kind -eq 'Bluetooth' } | Select-Object -First 1
        if (-not $radio) { 'NoRadio'; exit }
        function Set-Radio($state) {
            $status = Await ($radio.SetStateAsync($state)) ([Windows.Devices.Radios.RadioAccessStatus])
            if ($status -ne 'Allowed') { return $false }
            return $true
        }
        """;

    /// <summary>Turns Bluetooth off, but only while no Bluetooth device (classic or Low Energy) is connected.</summary>
    private const string TurnOffIfIdleScript = Prelude + "\n" + """
        if ($radio.State -ne 'On') { 'AlreadyOff'; exit }
        [void][Windows.Devices.Enumeration.DeviceInformation,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
        [void][Windows.Devices.Bluetooth.BluetoothDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
        [void][Windows.Devices.Bluetooth.BluetoothLEDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
        $connected = 0
        foreach ($selector in @(
            [Windows.Devices.Bluetooth.BluetoothDevice]::GetDeviceSelectorFromConnectionStatus('Connected'),
            [Windows.Devices.Bluetooth.BluetoothLEDevice]::GetDeviceSelectorFromConnectionStatus('Connected'))) {
            $connected += (Await ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync($selector)) ([Windows.Devices.Enumeration.DeviceInformationCollection])).Count
        }
        if ($connected -gt 0) { 'InUse'; exit }
        if (-not (Set-Radio 'Off')) { 'Failed'; exit }
        'TurnedOff'
        """;

    private const string TurnOnScript = Prelude + "\n" + """
        if ($radio.State -eq 'On') { 'AlreadyOn'; exit }
        if (-not (Set-Radio 'On')) { 'Failed'; exit }
        'TurnedOn'
        """;

    /// <summary>Turns Bluetooth off when nothing is connected. Waits for the answer (a few seconds at most).</summary>
    public static Result TurnOffIfIdle() => Run(TurnOffIfIdleScript, wait: true);

    /// <summary>Turns Bluetooth back on. With <paramref name="wait"/> false it is only started (used at quit).</summary>
    public static Result TurnOn(bool wait = true) => Run(TurnOnScript, wait);

    private static Result Run(string script, bool wait)
    {
        try
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var start = new ProcessStartInfo(System.IO.Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
                + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = wait,
                RedirectStandardError = wait,
            };
            using var process = Process.Start(start);
            if (process is null) return Result.Failed;
            if (!wait) return Result.TurnedOn;
            // Drain both pipes while the process runs so neither a full buffer nor a slow exit can hang the wait.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return Result.Failed;
            }
            string output = stdout.GetAwaiter().GetResult();
            _ = stderr.GetAwaiter().GetResult();
            string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string last = lines.Length > 0 ? lines[^1].Trim() : string.Empty;
            return Enum.TryParse(last, out Result result) ? result : Result.Failed;
        }
        catch { return Result.Failed; }
    }
}
