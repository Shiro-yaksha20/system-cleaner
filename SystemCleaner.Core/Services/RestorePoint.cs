using System;
using System.Management;
using System.Runtime.Versioning;

namespace SystemCleaner.Core.Services;

[SupportedOSPlatform("windows")]
public static class RestorePoint
{
    private const int ModifySettings = 12;
    private const int BeginSystemChange = 100;

    /// <summary>
    /// Asks Windows for a restore point. Returns null when one is in place, or else the reason.
    /// Windows makes at most one a day and answers a second request with success, keeping the first.
    /// </summary>
    public static string? TryCreate(string description)
    {
        try
        {
            using var restore = new ManagementClass(@"\\.\root\default", "SystemRestore", null);
            using var input = restore.GetMethodParameters("CreateRestorePoint");
            input["Description"] = description;
            input["RestorePointType"] = ModifySettings;
            input["EventType"] = BeginSystemChange;
            using var output = restore.InvokeMethod("CreateRestorePoint", input, null);

            var code = Convert.ToInt64(output["ReturnValue"]);
            return code == 0 ? null : $"Windows answered with code {code}. System protection may be switched off.";
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return $"{ex.Message.Trim()} This needs administrator rights and system protection switched on.";
        }
    }
}
