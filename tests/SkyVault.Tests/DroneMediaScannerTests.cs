using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class DroneMediaScannerTests : IDisposable
{
    private readonly string _tempSdRoot;

    public DroneMediaScannerTests()
    {
        _tempSdRoot = Path.Combine(Path.GetTempPath(), $"SkyVault_ScanTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempSdRoot, "DCIM", "100MEDIA"));
        Directory.CreateDirectory(Path.Combine(_tempSdRoot, "$RECYCLE.BIN"));
    }

    [Fact]
    public async Task ScanDirectory_GroupsMp4WithSrtAndLrf_AndExtractsDjiTimestamp()
    {
        string mediaDir = Path.Combine(_tempSdRoot, "DCIM", "100MEDIA");
        string mp4 = Path.Combine(mediaDir, "DJI_20261128164210_0043_D.MP4");
        string srt = Path.Combine(mediaDir, "DJI_20261128164210_0043_D.SRT");
        string lrf = Path.Combine(mediaDir, "DJI_20261128164210_0043_D.LRF");
        string dng = Path.Combine(mediaDir, "DJI_20261128164500_0044_D.DNG");
        string jpg = Path.Combine(mediaDir, "DJI_20261128164500_0044_D.JPG");
        string recycled = Path.Combine(_tempSdRoot, "$RECYCLE.BIN", "DJI_9999.MP4");

        await File.WriteAllBytesAsync(mp4, new byte[4096]);
        await File.WriteAllTextAsync(srt, "1\n00:00:00,000 --> 00:00:01,000\n[iso : 100]");
        await File.WriteAllBytesAsync(lrf, new byte[1024]);
        await File.WriteAllBytesAsync(dng, new byte[2048]);
        await File.WriteAllBytesAsync(jpg, new byte[1536]);
        await File.WriteAllBytesAsync(recycled, new byte[1024]);

        var scanner = new DroneMediaScanner();
        var results = await scanner.ScanDirectoryAsync(_tempSdRoot, "VOL_TEST", isRemovableDrive: true);

        // Expect exactly 3 primary items: MP4, DNG, JPG ($RECYCLE.BIN ignored, .SRT and .LRF attached as companions)
        Assert.Equal(3, results.Count);

        var video = Assert.Single(results, r => r.MediaType == FootageMediaType.Video);
        Assert.Equal(mp4, video.PrimaryFilePath);
        Assert.Equal(srt, video.CompanionSrtPath);
        Assert.Equal(lrf, video.CompanionProxyPath);
        Assert.Equal(new DateTime(2026, 11, 28, 16, 42, 10), video.CaptureTimeLocal);

        Assert.Single(results, r => r.MediaType == FootageMediaType.RawPhoto);
        Assert.Single(results, r => r.MediaType == FootageMediaType.Photo);
    }

    [Fact]
    public async Task ScanDirectory_PotensicAtomStructure_PairsAuxfLrvAndThm_AndSkipsSteamLibrary()
    {
        string atomDcim = Path.Combine(_tempSdRoot, "ATOM_001", "DCIM");
        string atomAuxf = Path.Combine(_tempSdRoot, "ATOM_001", "AUXF");
        string steamDir = Path.Combine(_tempSdRoot, "SteamLibrary", "steamapps");
        Directory.CreateDirectory(atomDcim);
        Directory.CreateDirectory(atomAuxf);
        Directory.CreateDirectory(steamDir);

        string mp4 = Path.Combine(atomDcim, "PTSC_1569.MP4");
        string srt = Path.Combine(atomDcim, "PTSC_1569.SRT");
        string lrv = Path.Combine(atomAuxf, "PTSC_1569.LRV");
        string thm = Path.Combine(atomAuxf, "PTSC_1569.THM");
        string steamFakeVideo = Path.Combine(steamDir, "intro.mp4");

        await File.WriteAllBytesAsync(mp4, new byte[8192]);
        await File.WriteAllTextAsync(srt, "1\n00:00:00,000 --> 00:00:00,533\n{\\a2\\fs8}F1.8 SS:1/2000 ISO: 113");
        await File.WriteAllBytesAsync(lrv, new byte[2048]);
        await File.WriteAllBytesAsync(thm, [0xFF, 0xD8, 0xFF, 0xE0]);
        await File.WriteAllBytesAsync(steamFakeVideo, new byte[4096]);

        var scanner = new DroneMediaScanner();
        var results = await scanner.ScanDirectoryAsync(_tempSdRoot, "ATOM_SD", isRemovableDrive: true);

        // SteamLibrary video must be ignored; PTSC_1569.MP4 must link .SRT, AUXF .LRV, and AUXF .THM!
        var atomVideo = Assert.Single(results, r => r.FileName == "PTSC_1569.MP4");
        Assert.Equal(srt, atomVideo.CompanionSrtPath);
        Assert.Equal(lrv, atomVideo.CompanionProxyPath);
        Assert.Equal(thm, atomVideo.CompanionThumbPath);
        Assert.DoesNotContain(results, r => r.FileName == "intro.mp4");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempSdRoot)) Directory.Delete(_tempSdRoot, true);
        }
        catch { }
    }
}
