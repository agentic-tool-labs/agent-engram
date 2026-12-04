namespace Engram.Integration.Tests;

/// <summary>An executable that SIGKILLs itself: what a child killed before exec looks like to its parent.</summary>
internal static class SignalDyingExecutable
{
    public static string Create(string directory, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("no signals on Windows");
        }

        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "#!/bin/sh\nkill -9 $$\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
