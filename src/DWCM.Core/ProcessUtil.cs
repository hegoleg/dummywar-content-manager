using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace DWCM.Core;

public static class ProcessUtil
{
    public static bool IsGameRunning()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("DummyWar"))
            {
                try { if (!p.HasExited) return true; } catch { } finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    public static Process? Launch(string exe, string workingDir, IEnumerable<string>? args = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDir,
            UseShellExecute = true
        };
        if (args != null)
            foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex) { Log.Error("Не удалось открыть папку " + path, ex); }
    }
}
