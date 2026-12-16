using SkyVault.Core.Models;

namespace SkyVault.App.ViewModels;

internal static class UploadExecutionInputExtensions
{
    public static bool HasSrt(this UploadExecutionInput input) => !string.IsNullOrWhiteSpace(input.CompanionSrtPath);
}

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
