using System.Diagnostics;
using TaskForkerLib.Configuration;
using TaskForkerLib.Launcher;

internal static class EnvironmentCompletionScenarios
{
    public static Task RunAsync()
    {
        TestConfiguredRoots();
        TestWinePaths();
        TestWslPaths();
        TestFallbackDetection();
        TestInvalidCombinations();
        TestRuntimePrecedence();
        TestRuntimeEnvironmentVariables();
        TestConfiguredLaunchPlan();
        return Task.CompletedTask;
    }

    private static void TestConfiguredRoots()
    {
        var converter = new PathConverter(new VirtualEnvironmentInfo
        {
            Kind = VirtualEnvironmentKind.Wine,
            HostRoot = "/srv/taskforker",
            GuestRoot = "C:\\taskforker",
        });

        AssertEqual("C:\\taskforker\\data\\a.txt",
            converter.ToGuest("/srv/taskforker/data/a.txt"));
        AssertEqual("/srv/taskforker/data/a.txt",
            converter.ToHost("C:/taskforker/data/a.txt"));
        AssertEqual("C:\\taskforker", converter.ToGuest("/srv/taskforker"));
        AssertEqual("/srv/taskforker", converter.ToHost("c:\\taskforker"));
    }

    private static void TestWinePaths()
    {
        var converter = new PathConverter(new VirtualEnvironmentInfo
        {
            Kind = VirtualEnvironmentKind.Wine,
            WinePrefix = "/home/demo/.wine",
        });

        AssertEqual("/home/demo/.wine/drive_c/work/a.txt",
            converter.ToHost("C:\\work\\a.txt"));
        AssertEqual("C:\\work\\a.txt",
            converter.ToGuest("/home/demo/.wine/drive_c/work/a.txt"));
        AssertEqual("/home/demo/.wine/dosdevices/d:/data/a.txt",
            converter.ToHost("D:\\data\\a.txt"));
        AssertEqual("D:\\data\\a.txt",
            converter.ToGuest("/home/demo/.wine/dosdevices/d:/data/a.txt"));
        AssertEqual("/tmp/a.txt", converter.ToHost("Z:\\tmp\\a.txt"));
        AssertEqual("Z:\\tmp\\a.txt", converter.ToGuest("/tmp/a.txt"));

        var unknownPrefix = new PathConverter(new VirtualEnvironmentInfo
        {
            Kind = VirtualEnvironmentKind.Wine,
        });
        AssertEqual("C:\\work\\a.txt", unknownPrefix.ToHost("C:\\work\\a.txt"));
    }

    private static void TestWslPaths()
    {
        var converter = new PathConverter(new VirtualEnvironmentInfo
        {
            Kind = VirtualEnvironmentKind.Wsl,
            WslDistribution = "Ubuntu-24.04",
        });

        AssertEqual("C:\\", converter.ToHost("/mnt/c"));
        AssertEqual("C:\\work\\a.txt", converter.ToHost("/mnt/c/work/a.txt"));
        AssertEqual("/mnt/c", converter.ToGuest("C:\\"));
        AssertEqual("/mnt/c/work/a.txt", converter.ToGuest("C:\\work\\a.txt"));
        AssertEqual("\\\\wsl.localhost\\Ubuntu-24.04\\home\\demo\\a.txt",
            converter.ToHost("/home/demo/a.txt"));
        AssertEqual("/home/demo/a.txt",
            converter.ToGuest("\\\\wsl.localhost\\Ubuntu-24.04\\home\\demo\\a.txt"));
        AssertEqual("/home/demo/a.txt",
            converter.ToGuest("\\\\wsl$\\Ubuntu-24.04\\home\\demo\\a.txt"));
    }

    private static void TestFallbackDetection()
    {
        var wineVariables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WINEPREFIX"] = "/prefix/wine",
            ["WINEARCH"] = "win32",
            ["WINE"] = "/opt/wine/bin/wine",
        };
        var wine = VirtualEnvironmentContext.Detect(
            name => wineVariables.TryGetValue(name, out var value) ? value : null);
        AssertHasFlag(wine.Kind, VirtualEnvironmentKind.Wine);
        AssertEqual("/prefix/wine", wine.WinePrefix);
        AssertEqual("win32", wine.WineArch);
        AssertEqual("/opt/wine/bin/wine", wine.WinePath);

        var defaultPrefixVariables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WINELOADERNOEXEC"] = "1",
            ["HOME"] = "/home/demo",
        };
        var defaultPrefix = VirtualEnvironmentContext.Detect(
            name => defaultPrefixVariables.TryGetValue(name, out var value) ? value : null);
        AssertEqual("/home/demo/.wine", defaultPrefix.WinePrefix);
        AssertEqual("/home/demo/.wine/drive_c/work/a.txt",
            new PathConverter(defaultPrefix).ToHost("C:\\work\\a.txt"));

        var guestVariables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WSL_DISTRO_NAME"] = "Debian",
            ["WSL_PATH"] = "C:\\Windows\\System32\\wsl.exe",
            ["BOX64_PATH"] = "/opt/box64/bin/box64",
            ["BOX64_VERSION"] = "0.3.6",
            ["BOX86_PATH"] = "/opt/box86/bin/box86",
            ["BOX86_VERSION"] = "0.3.8",
        };
        var guest = VirtualEnvironmentContext.Detect(
            name => guestVariables.TryGetValue(name, out var value) ? value : null);
        AssertHasFlag(guest.Kind, VirtualEnvironmentKind.Wsl);
        AssertHasFlag(guest.Kind, VirtualEnvironmentKind.Box64);
        AssertHasFlag(guest.Kind, VirtualEnvironmentKind.Box86);
        AssertEqual("Debian", guest.WslDistribution);
        AssertEqual("C:\\Windows\\System32\\wsl.exe", guest.WslPath);
        AssertEqual("/opt/box64/bin/box64", guest.Box64Path);
        AssertEqual("0.3.6", guest.Box64Version);
        AssertEqual("/opt/box86/bin/box86", guest.Box86Path);
        AssertEqual("0.3.8", guest.Box86Version);

        var roundTrip = VirtualEnvironmentContext.Decode(VirtualEnvironmentContext.Encode(guest));
        AssertEqual(guest.Box64Version, roundTrip.Box64Version);
        AssertEqual(guest.Box86Version, roundTrip.Box86Version);
    }

    private static void TestInvalidCombinations()
    {
        var operatingSystems = new GuardConfig();
        operatingSystems.Client.NeedsWindowsVm = true;
        operatingSystems.Client.NeedsLinuxVm = true;
        AssertThrows<InvalidOperationException>(
            () => new VirtualEnvironmentResolver(operatingSystems).Resolve());

        var architectures = new GuardConfig();
        architectures.Client.NeedsX64Vm = true;
        architectures.Client.NeedsX86Vm = true;
        AssertThrows<InvalidOperationException>(
            () => new VirtualEnvironmentResolver(architectures).Resolve());
    }

    private static void TestRuntimePrecedence()
    {
        var config = new GuardConfig();
        config.Launcher.WinePath = "local-wine";
        config.Launcher.ServerRuntimePaths["wine"] = "received-wine";
        config.Server.RuntimePaths["wine"] = "authoritative-wine";

        var resolved = new VirtualEnvironmentResolver(config).Resolve();
        AssertEqual("authoritative-wine", resolved.WinePath);
        AssertEqual("authoritative-wine", resolved.RuntimePaths["wine"]);
    }

    private static void TestRuntimeEnvironmentVariables()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"taskforker-runtime-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WINE"] = Path.Combine(directory, "wine-runtime"),
            ["BOX64_PATH"] = Path.Combine(directory, "box64-runtime"),
            ["BOX86_PATH"] = Path.Combine(directory, "box86-runtime"),
            ["WSL_PATH"] = Path.Combine(directory, "wsl-runtime"),
        };
        var previous = variables.Keys.ToDictionary(
            name => name,
            Environment.GetEnvironmentVariable,
            StringComparer.Ordinal);

        try
        {
            foreach (var (name, path) in variables)
            {
                File.WriteAllText(path, "runtime placeholder");
                Environment.SetEnvironmentVariable(name, path);
            }

            var resolved = new VirtualEnvironmentResolver(new GuardConfig()).Resolve();
            AssertEqual(Path.GetFullPath(variables["WINE"]), resolved.WinePath);
            AssertEqual(Path.GetFullPath(variables["BOX64_PATH"]), resolved.Box64Path);
            AssertEqual(Path.GetFullPath(variables["BOX86_PATH"]), resolved.Box86Path);
            AssertEqual(Path.GetFullPath(variables["WSL_PATH"]), resolved.WslPath);
        }
        finally
        {
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void TestConfiguredLaunchPlan()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The current process executable is unavailable.");
        var path = Path.Combine(Path.GetTempPath(), $"taskforker-launch-{Guid.NewGuid():N}.config");
        var config = new GuardConfig();
        config.Launcher.ClientExecutable = executable;
        config.Launcher.ClientArgs = "--taskforker-environment-test";
        config.Save(path);

        try
        {
            var launcher = LauncherHost.Discover(path);
            var plan = launcher.CreateLaunchPlan();
            AssertEqual(Path.GetFullPath(executable), plan.FileName);
            Assert(plan.Arguments.SequenceEqual(["--taskforker-environment-test"]),
                "Configured client arguments were not retained in the launch plan.");
            AssertEqual(executable, plan.VirtualEnvironment.ClientExecutable);
            AssertEqual("--taskforker-environment-test", plan.VirtualEnvironment.ClientArgs);

            _ = (Func<string?, string?, string?, Process?>)LauncherHost.LaunchConfiguredClient;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertHasFlag(VirtualEnvironmentKind actual, VirtualEnvironmentKind expected)
    {
        Assert((actual & expected) == expected,
            $"Expected environment flag '{expected}', actual value was '{actual}'.");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        Assert(EqualityComparer<T>.Default.Equals(expected, actual),
            $"Expected '{expected}', actual value was '{actual}'.");
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
