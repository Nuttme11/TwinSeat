using System.Text.Json;
using Microsoft.Win32;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;

namespace TwinSeat.Win32;

/// <summary>
/// Manages the documented RDP/Child Session <c>DWMFRAMEINTERVAL</c> registry tweak with JSON backup & rollback.
/// </summary>
public sealed class RegistryTweakService(string backupPath) : IRegistryTweakService
{
    private const string SubKeyPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations";
    private const string ValueName = "DWMFRAMEINTERVAL";

    public bool HasBackup() => File.Exists(backupPath);

    public Result ApplyDwmFrameIntervalForFps(int targetFps)
    {
        try
        {
            if (!HasBackup())
            {
                using var readKey = Registry.LocalMachine.OpenSubKey(SubKeyPath, writable: false);
                var existing = readKey?.GetValue(ValueName);
                var record = new DwmBackupRecord(
                    ExistedBefore: existing is not null,
                    OriginalValue: existing is int i ? i : null,
                    SavedAtUtc: DateTimeOffset.UtcNow);

                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                File.WriteAllText(backupPath, JsonSerializer.Serialize(record));
            }

            var intervalMs = DwmFrameIntervalCalculator.CalculateMs(targetFps);
            using var writeKey = Registry.LocalMachine.OpenSubKey(SubKeyPath, writable: true);
            if (writeKey is null)
                return Result.Failure("WinStations registry key not accessible.", "REG_KEY_MISSING");

            writeKey.SetValue(ValueName, intervalMs, RegistryValueKind.DWord);
            return Result.Success();
        }
        catch (UnauthorizedAccessException)
        {
            return Result.Failure("Administrator privileges are required to modify DWMFRAMEINTERVAL.", "ADMIN_REQUIRED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to apply DWMFRAMEINTERVAL: {ex.Message}", "REG_WRITE_FAILED");
        }
    }

    public Result RestoreDwmFrameInterval()
    {
        if (!HasBackup())
            return Result.Success();

        try
        {
            var json = File.ReadAllText(backupPath);
            var record = JsonSerializer.Deserialize<DwmBackupRecord>(json);
            if (record is null)
                return Result.Failure("DWM backup file is corrupted.", "BACKUP_CORRUPT");

            using var writeKey = Registry.LocalMachine.OpenSubKey(SubKeyPath, writable: true);
            if (writeKey is null)
                return Result.Failure("WinStations registry key not accessible.", "REG_KEY_MISSING");

            if (record.ExistedBefore && record.OriginalValue.HasValue)
                writeKey.SetValue(ValueName, record.OriginalValue.Value, RegistryValueKind.DWord);
            else
                writeKey.DeleteValue(ValueName, throwOnMissingValue: false);

            File.Delete(backupPath);
            return Result.Success();
        }
        catch (UnauthorizedAccessException)
        {
            return Result.Failure("Administrator privileges are required to restore DWMFRAMEINTERVAL.", "ADMIN_REQUIRED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to restore DWMFRAMEINTERVAL: {ex.Message}", "REG_RESTORE_FAILED");
        }
    }
}
