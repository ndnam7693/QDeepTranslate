using QDeepTranslate.Services;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public void BuildUpdateBatchScript_UsesUtf8CodePageAndQuotesUnicodePaths()
    {
        string tempExe = @"C:\Users\Nam Nguyễn\AppData\Local\Temp\update.exe";
        string curExe = @"D:\Công việc\QDeepTranslate\QDeepTranslate.exe";

        string script = UpdateService.BuildUpdateBatchScript(4321, tempExe, curExe);

        Assert.Contains("chcp 65001 >NUL", script);
        Assert.Contains("set PID=4321", script);
        Assert.Contains($"move /Y \"{tempExe}\" \"{curExe}\" >NUL", script);
        Assert.Contains($"start \"\" \"{curExe}\"", script);
    }

    [Fact]
    public void IsInstallerAssetUrl_DetectsSetupExeVsPortableExe()
    {
        Assert.True(UpdateService.IsInstallerAssetUrl(
            "https://github.com/ndnam7693/QDeepTranslate/releases/download/v1.0.4/QDeepTranslate_Setup_v1.0.4.exe"));
        Assert.True(UpdateService.IsInstallerAssetUrl(
            "https://github.com/ndnam7693/QDeepTranslate/releases/download/v1.0.4/QDeepTranslate_Setup_v1.0.4.exe?download=1"));
        Assert.False(UpdateService.IsInstallerAssetUrl(
            "https://github.com/ndnam7693/QDeepTranslate/releases/download/v1.0.4/QDeepTranslate.exe"));
        Assert.False(UpdateService.IsInstallerAssetUrl(null));
    }

    [Fact]
    public void BuildUpdateBatchScript_RunsInstallerSilentlyInsteadOfOverwritingApp_WhenIsInstallerTrue()
    {
        string tempSetup = @"C:\Users\Nam\AppData\Local\Temp\QDeepTranslate_Update_123.exe";
        string curExe = @"C:\Users\Nam\AppData\Local\Programs\QDeepTranslate\QDeepTranslate.exe";

        string script = UpdateService.BuildUpdateBatchScript(4321, tempSetup, curExe, isInstaller: true);

        Assert.DoesNotContain("move /Y", script);
        Assert.Contains("/VERYSILENT", script);
        Assert.Contains($"start \"\" /WAIT \"{tempSetup}\"", script);
        Assert.Contains($"del /F /Q \"{tempSetup}\"", script);
        Assert.Contains($"start \"\" \"{curExe}\"", script);
    }
}
