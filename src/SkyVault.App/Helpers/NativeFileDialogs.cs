using System.Diagnostics;
using System.Runtime.InteropServices;
using SkyVault.Core.Localization;

namespace SkyVault.App.Helpers;

/// <summary>
/// Instant native Win32 Common Item Dialog (IFileOpenDialog) wrapper.
/// Opens in &lt;15ms without WinRT pickerhost.exe cold-start lag and works both normal and elevated.
/// </summary>
public static class NativeFileDialogs
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid IidIFileOpenDialog = new("d57c7288-d4ad-4768-be02-9d969532d960");

    [Flags]
    private enum FOS : uint
    {
        FOS_PICKFOLDERS = 0x00000020,
        FOS_FORCEFILESYSTEM = 0x00000040,
        FOS_PATHMUSTEXIST = 0x00000800,
        FOS_FILEMUSTEXIST = 0x00001000,
        FOS_NOCHANGEDIR = 0x00000008
    }

    private enum SIGDN : uint
    {
        SIGDN_FILESYSPATH = 0x80058000
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    public static string? PickFolder(IntPtr ownerHwnd, string? title = null)
    {
        string effectiveTitle = string.IsNullOrWhiteSpace(title)
            ? LocalizationService.Instance["PickFolderDefaultTitle"]
            : title;
        return ShowDialogInternal(ownerHwnd, effectiveTitle, pickFolder: true, null);
    }

    public static string? PickJsonFile(IntPtr ownerHwnd, string? title = null)
    {
        var loc = LocalizationService.Instance;
        string effectiveTitle = string.IsNullOrWhiteSpace(title)
            ? loc["OAuthDlgPickJsonTitle"]
            : title;
        var specs = new[]
        {
            new COMDLG_FILTERSPEC { pszName = loc["FileFilterJson"], pszSpec = "*.json" },
            new COMDLG_FILTERSPEC { pszName = loc["FileFilterAllFiles"], pszSpec = "*.*" }
        };
        return ShowDialogInternal(ownerHwnd, effectiveTitle, pickFolder: false, specs);
    }

    public static string? PickAnyFile(IntPtr ownerHwnd, string? title = null)
    {
        var loc = LocalizationService.Instance;
        string effectiveTitle = string.IsNullOrWhiteSpace(title)
            ? loc["ExplorerPickUploadFileTitle"]
            : title;
        var specs = new[]
        {
            new COMDLG_FILTERSPEC { pszName = loc["FileFilterAllFiles"], pszSpec = "*.*" },
            new COMDLG_FILTERSPEC { pszName = loc["FileFilterDroneMedia"], pszSpec = "*.mp4;*.mov;*.jpg;*.jpeg;*.dng;*.srt" }
        };
        return ShowDialogInternal(ownerHwnd, effectiveTitle, pickFolder: false, specs);
    }

    /// <summary>
    /// Launches Windows Explorer on an MTA ThreadPool worker using direct CreateProcessW (UseShellExecute = false)
    /// so ShellExecuteExW / COM STA modal message pumping NEVER runs on or wedges the WinUI 3 DispatcherQueue thread.
    /// </summary>
    public static void OpenFolderInExplorerOffThread(string? folderPath, string? highlightFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string capturedFolder = folderPath;
        string? capturedFile = highlightFilePath;

        _ = Task.Run(async () =>
        {
            try
            {
                // Let WinUI 3 finish PointerReleased, ReleasePointerCapture, and ToolTip popup teardown cleanly before Explorer steals foreground focus
                await Task.Delay(45).ConfigureAwait(false);

                string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                if (!File.Exists(explorerExe))
                {
                    explorerExe = "explorer.exe";
                }

                var psi = new ProcessStartInfo
                {
                    FileName = explorerExe,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };

                if (!string.IsNullOrWhiteSpace(capturedFile) && File.Exists(capturedFile))
                {
                    psi.Arguments = $"/select,\"{Path.GetFullPath(capturedFile)}\"";
                }
                else if (Directory.Exists(capturedFolder))
                {
                    psi.ArgumentList.Add(Path.GetFullPath(capturedFolder));
                }
                else
                {
                    return;
                }

                using var proc = Process.Start(psi);
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// Opens an external HTTP/HTTPS URL on an MTA ThreadPool worker so ShellExecuteExW never pumps messages on the WinUI 3 STA thread.
    /// </summary>
    public static void OpenUrlOffThread(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        string capturedUrl = url;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(45).ConfigureAwait(false);
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = capturedUrl,
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        });
    }

    private static string? ShowDialogInternal(IntPtr ownerHwnd, string title, bool pickFolder, COMDLG_FILTERSPEC[]? filters)
    {
        int hr = CoCreateInstance(
            in ClsidFileOpenDialog,
            IntPtr.Zero,
            1 /* CLSCTX_INPROC_SERVER */,
            in IidIFileOpenDialog,
            out IFileOpenDialog? dialog);

        if (hr < 0 || dialog is null) return null;

        try
        {
            dialog.GetOptions(out uint opts);
            opts |= (uint)(FOS.FOS_FORCEFILESYSTEM | FOS.FOS_PATHMUSTEXIST | FOS.FOS_NOCHANGEDIR);
            opts |= pickFolder ? (uint)FOS.FOS_PICKFOLDERS : (uint)FOS.FOS_FILEMUSTEXIST;
            dialog.SetOptions(opts);
            dialog.SetTitle(title);

            if (!pickFolder && filters is { Length: > 0 })
            {
                dialog.SetFileTypes((uint)filters.Length, filters);
                dialog.SetFileTypeIndex(1);
            }

            int showHr = dialog.Show(ownerHwnd);
            if (showHr < 0) return null; // Cancelled by user (ERROR_CANCELLED = 0x800704C7)

            dialog.GetResult(out IShellItem? item);
            if (item is null) return null;

            try
            {
                item.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out IntPtr pszPath);
                if (pszPath == IntPtr.Zero) return null;
                try
                {
                    return Marshal.PtrToStringUni(pszPath);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pszPath);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IFileOpenDialog? ppv);

    [ComImport]
    [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, [In, MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem? ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(in Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
        void GetResults(out IntPtr ppenum);
        void GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(SIGDN sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }
}
