using System.Text.Json;
using Microsoft.Win32;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Win32;

/// <summary>
/// Temporarily disables UAC secure desktop dimming (<c>PromptOnSecureDesktop = 0</c>) while Seat 2 is active
/// so UAC prompts from launchers/games never black out both seats.
/// Technique inspired by <c>cziberpv/second-seat</c> (MIT License). Always backed up and restored on exit.
/// </summary>
public sealed class UacSecureDesktopGuard(string backupPath)
{
    private const string SubKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ValueName = "PromptOnSecureDesktop";

    public bool HasBackup() => File.Exists(backupPath);

    public Result Apply()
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

            using var writeKey = Registry.LocalMachine.OpenSubKey(SubKeyPath, writable: true);
            if (writeKey is null)
                return Result.Failure("UAC policy key not accessible.", "REG_KEY_MISSING");

            writeKey.SetValue(ValueName, 0, RegistryValueKind.DWord);
            return Result.Success();
        }
        catch (UnauthorizedAccessException)
        {
            return Result.Failure("Нужны права администратора для PromptOnSecureDesktop.", "ADMIN_REQUIRED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"PromptOnSecureDesktop apply failed: {ex.Message}", "UAC_APPLY_FAILED");
        }
    }

    public Result Restore()
    {
        if (!HasBackup())
            return Result.Success();

        try
        {
            var record = JsonSerializer.Deserialize<DwmBackupRecord>(File.ReadAllText(backupPath));
            if (record is null)
                return Result.Failure("Secure desktop backup is corrupted.", "BACKUP_CORRUPT");

            using var writeKey = Registry.LocalMachine.OpenSubKey(SubKeyPath, writable: true);
            if (writeKey is null)
                return Result.Failure("UAC policy key not accessible.", "REG_KEY_MISSING");

            if (record.ExistedBefore && record.OriginalValue.HasValue)
                writeKey.SetValue(ValueName, record.OriginalValue.Value, RegistryValueKind.DWord);
            else
                writeKey.DeleteValue(ValueName, throwOnMissingValue: false);

            File.Delete(backupPath);
            return Result.Success();
        }
        catch (UnauthorizedAccessException)
        {
            return Result.Failure("Нужны права администратора для отката PromptOnSecureDesktop.", "ADMIN_REQUIRED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"PromptOnSecureDesktop restore failed: {ex.Message}", "UAC_RESTORE_FAILED");
        }
    }
}
