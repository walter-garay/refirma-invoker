using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SignerBridge.Host.Updates;

public static class SelfUpdateInstaller
{
    private const long MinValidExecutableBytes = 1024 * 1024; // 1 MB sanity threshold for real self-contained/host exe

    public static bool CanSelfUpdate(string? processPath, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
        {
            reason = "No se pudo determinar la ruta del ejecutable actual.";
            return false;
        }

        string fileName = Path.GetFileName(processPath);
        if (fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("testhost", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Ejecución desde entorno de desarrollo/pruebas (dotnet/testhost).";
            return false;
        }

        string? dir = Path.GetDirectoryName(processPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            reason = "Directorio del ejecutable inválido.";
            return false;
        }

        try
        {
            string probe = Path.Combine(dir, $".sb-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            reason = $"Sin permisos de escritura en {dir}: {ex.Message}";
            return false;
        }

        reason = null;
        return true;
    }

    public static async Task<(bool Valid, string? Error)> VerifyDownloadedBinaryAsync(
        string filePath,
        string? expectedSha256,
        bool requireSha256,
        CancellationToken ct = default,
        long minBytes = MinValidExecutableBytes)
    {
        if (!File.Exists(filePath))
            return (false, "El archivo descargado no existe.");

        var fi = new FileInfo(filePath);
        if (fi.Length < minBytes)
            return (false, $"El binario descargado es demasiado pequeño ({fi.Length} bytes).");

        // Verify Windows PE header ("MZ")
        byte[] header = new byte[2];
        await using (var fs = File.OpenRead(filePath))
        {
            int read = await fs.ReadAsync(header, ct);
            if (read < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                return (false, "El archivo descargado no es un ejecutable Windows válido (cabecera MZ ausente).");
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (requireSha256)
                return (false, "La publicación no incluye checksum SHA-256 obligatorio.");
            return (true, null);
        }

        string actualHash;
        await using (var fs = File.OpenRead(filePath))
        {
            var hashBytes = await SHA256.HashDataAsync(fs, ct);
            actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }

        if (!actualHash.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Checksum SHA-256 inválido. Esperado={expectedSha256}, Recibido={actualHash}.");
        }

        return (true, null);
    }

    public static string BuildSwapScript(
        int currentPid,
        string targetExePath,
        string stagedExePath,
        string relaunchArgs,
        string logFilePath)
    {
        string backupPath = targetExePath + ".bak";
        string targetDir = Path.GetDirectoryName(targetExePath) ?? ".";
        string argSuffix = string.IsNullOrWhiteSpace(relaunchArgs) ? string.Empty : " " + relaunchArgs;

        // Pure cmd.exe script avoids PowerShell ExecutionPolicy blocks on corporate Windows machines.
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal EnableExtensions");
        sb.AppendLine($"set \"PID={currentPid}\"");
        sb.AppendLine($"set \"TARGET={targetExePath}\"");
        sb.AppendLine($"set \"TARGET_DIR={targetDir}\"");
        sb.AppendLine($"set \"STAGED={stagedExePath}\"");
        sb.AppendLine($"set \"BACKUP={backupPath}\"");
        sb.AppendLine($"set \"LOG={logFilePath}\"");
        sb.AppendLine("echo [%date% %time%] Iniciando reemplazo de binario para PID %PID% >> \"%LOG%\"");
        sb.AppendLine("set /a WAIT_TRIES=0");
        sb.AppendLine(":wait_exit");
        sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>nul | find \"%PID%\" >nul");
        sb.AppendLine("if %errorlevel%==0 (");
        sb.AppendLine("  set /a WAIT_TRIES+=1");
        sb.AppendLine("  if %WAIT_TRIES% GEQ 60 goto :abort_locked");
        sb.AppendLine("  ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("  goto :wait_exit");
        sb.AppendLine(")");
        sb.AppendLine("if exist \"%BACKUP%\" del /f /q \"%BACKUP%\" >nul 2>&1");
        sb.AppendLine("copy /y \"%TARGET%\" \"%BACKUP%\" >nul 2>&1");
        sb.AppendLine("set /a MOVE_TRIES=0");
        sb.AppendLine(":try_replace");
        sb.AppendLine("move /y \"%STAGED%\" \"%TARGET%\" >nul 2>&1");
        sb.AppendLine("if %errorlevel%==0 goto :launch_new");
        sb.AppendLine("set /a MOVE_TRIES+=1");
        sb.AppendLine("if %MOVE_TRIES% GEQ 12 goto :rollback");
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto :try_replace");
        sb.AppendLine(":launch_new");
        sb.AppendLine("echo [%date% %time%] Binario actualizado correctamente. Reiniciando agente... >> \"%LOG%\"");
        sb.AppendLine($"start \"\" /D \"%TARGET_DIR%\" \"%TARGET%\"{argSuffix}");
        sb.AppendLine("ping -n 3 127.0.0.1 >nul");
        sb.AppendLine("if exist \"%BACKUP%\" del /f /q \"%BACKUP%\" >nul 2>&1");
        sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
        sb.AppendLine("exit /b 0");
        sb.AppendLine(":rollback");
        sb.AppendLine("echo [%date% %time%] Error al reemplazar binario. Restaurando respaldo... >> \"%LOG%\"");
        sb.AppendLine("if exist \"%BACKUP%\" move /y \"%BACKUP%\" \"%TARGET%\" >nul 2>&1");
        sb.AppendLine($"start \"\" /D \"%TARGET_DIR%\" \"%TARGET%\"{argSuffix}");
        sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
        sb.AppendLine("exit /b 1");
        sb.AppendLine(":abort_locked");
        sb.AppendLine("echo [%date% %time%] El proceso anterior no finalizo a tiempo; abortando actualizacion. >> \"%LOG%\"");
        sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
        sb.AppendLine("exit /b 2");
        return sb.ToString();
    }

    public static void LaunchSwapScript(string updatesDir, string targetExePath, string stagedExePath, string[] originalArgs)
    {
        Directory.CreateDirectory(updatesDir);
        string scriptPath = Path.Combine(updatesDir, $"apply-update-{Guid.NewGuid():N}.cmd");
        string logPath = Path.Combine(updatesDir, "updater.log");

        // Keep only non-URI operational flags (e.g. --headless, --mock)
        var preservedArgs = originalArgs
            .Where(a => !a.StartsWith("signer-bridge://", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
        string argLine = string.Join(' ', preservedArgs);

        string scriptContent = BuildSwapScript(
            Environment.ProcessId,
            targetExePath,
            stagedExePath,
            argLine,
            logPath);

        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{scriptPath}\"\"",
            WorkingDirectory = updatesDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    public static void CleanupPreviousBackup(string? processPath, string updatesDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(processPath))
            {
                string bak = processPath + ".bak";
                if (File.Exists(bak))
                    File.Delete(bak);
            }

            if (Directory.Exists(updatesDir))
            {
                foreach (var stale in Directory.EnumerateFiles(updatesDir, "*.tmp"))
                {
                    try { File.Delete(stale); } catch { }
                }
            }
        }
        catch
        {
            // Non-critical housekeeping
        }
    }
}
