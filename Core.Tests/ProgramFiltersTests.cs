using Rootout.Core.Programs;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class ProgramFiltersTests
{
    private static InstalledProgram Make(
        string name,
        string publisher = "",
        string installLocation = "",
        string displayIcon = "",
        string uninstall = "",
        DateTime? lastUsed = null) =>
        new(name, publisher, "1.0", null, null, installLocation, displayIcon, uninstall, "", lastUsed);

    [Fact]
    public void GetDriveRoot_PrefersInstallLocation()
    {
        var p = Make("Space Miner", installLocation: @"d:\SteamLibrary\steamapps\common\Space Miner", displayIcon: @"C:\x.exe");
        Assert.Equal(@"D:\", ProgramFilters.GetDriveRoot(p));
    }

    [Fact]
    public void GetDriveRoot_UsesQuotedDisplayIconWhenNoLocation()
    {
        var p = Make("App", displayIcon: "\"E:\\Apps\\App\\app.exe\",0");
        Assert.Equal(@"E:\", ProgramFilters.GetDriveRoot(p));
    }

    [Fact]
    public void GetDriveRoot_IgnoresInstallerCacheAndMsiExec()
    {
        var p = Make("Msi App", displayIcon: @"C:\Windows\Installer\{GUID}\icon.ico", uninstall: "MsiExec.exe /X{GUID}");
        Assert.Null(ProgramFilters.GetDriveRoot(p));
    }

    [Theory]
    [InlineData("Microsoft Edge WebView2 Runtime", "Microsoft Corporation", true)]
    [InlineData("Windows Software Development Kit - Windows 10.0.26100", "Microsoft Corporation", true)]
    [InlineData("Security Update for Windows (KB5034441)", "", true)]
    [InlineData("Microsoft Office Professional Plus 2021", "Microsoft Corporation", false)]
    [InlineData("Steam", "Valve Corporation", false)]
    public void IsWindowsComponent_Classifies(string name, string publisher, bool expected)
    {
        Assert.Equal(expected, ProgramFilters.IsWindowsComponent(Make(name, publisher)));
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64)", true)]
    [InlineData("NVIDIA Graphics Driver 551.23", true)]
    [InlineData("Java(TM) SE Runtime Environment 8", true)]
    [InlineData("Discord", false)]
    public void IsRuntimeOrDriver_Classifies(string name, bool expected)
    {
        Assert.Equal(expected, ProgramFilters.IsRuntimeOrDriver(Make(name)));
    }

    [Fact]
    public void IsStale_OnlyWhenLastUsedKnownAndOld()
    {
        var now = new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(ProgramFilters.IsStale(Make("A", lastUsed: now.AddDays(-120)), now));
        Assert.False(ProgramFilters.IsStale(Make("B", lastUsed: now.AddDays(-10)), now));
        Assert.False(ProgramFilters.IsStale(Make("C"), now));
    }
}
