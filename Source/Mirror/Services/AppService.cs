using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

using FluentAvalonia.UI.Controls;

#if WINDOWS
using Microsoft.WindowsAPICodePack.Taskbar;
#endif
using Serilog;

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Mirror.Framework;
using Mirror.Models;
using Mirror.Models.Enums;

using Log = Serilog.Log;

namespace Mirror.Services;

public class AppService : IService
{
    private IClassicDesktopStyleApplicationLifetime Lifetime = null!;
    private IClipboard Clipboard => Lifetime.MainWindow!.Clipboard!;

    public void Initialize(IClassicDesktopStyleApplicationLifetime desktop)
    {
        Lifetime = desktop;

        Info.Create();
        Settings.Load();

        Lifetime.Exit += OnAppClose;
    }

    private void OnAppClose(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        Settings.Save();
    }

    private IStorageProvider StorageProvider => Lifetime.MainWindow!.StorageProvider;

    public async Task<string?> BrowseFolderDialog(string startLocation = "")
    {
        var suggestedStart = !string.IsNullOrWhiteSpace(startLocation)
            ? await StorageProvider.TryGetFolderFromPathAsync(startLocation)
            : null;

        var folder = (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            SuggestedStartLocation = suggestedStart,
            Title = "Select a Folder"
        })).FirstOrDefault();

        return folder is not null ? folder.TryGetLocalPath() : null;
    }

    public async Task<string?> BrowseFileDialog(string suggestedFileName = "", params FilePickerFileType[] fileTypes)
    {
        var file = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = fileTypes,
            SuggestedFileName = suggestedFileName,
            Title = "Select a File"
        })).FirstOrDefault();

        return file is not null ? file.TryGetLocalPath() : null;
    }

    public static void OpenLink(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to open link: {ex.Message}");
        }
    }

    public void CopyText(string Text)
    {
        Info.Message($"Copied to Clipboard", "", InfoBarSeverity.Success, closeTime: 0.35f);
        App.Clipboard.SetTextAsync(Text);
    }

    public void SetAppProgressState(AppProgressState state)
    {
#if WINDOWS
        // Avalonia visual properties (including IsVisible) must only be read on
        // the UI thread. Profile initialization runs on a worker thread, so
        // marshal the entire taskbar operation instead of querying the window
        // from the caller's thread.
        if (!OperatingSystem.IsWindows()) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetAppProgressState(state));
            return;
        }

        if (TaskbarManager.IsPlatformSupported && HasActiveWindow())
        {
            TaskbarManager.Instance.SetProgressState((TaskbarProgressBarState)state);
        }
#endif
    }

    private static bool HasActiveWindow()
    {
        // This method is intentionally UI-thread-only.
        Dispatcher.UIThread.VerifyAccess();

        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow is { IsVisible: true };
        }
        return false;
    }

    [RequiresAssemblyFiles]
    public void RefreshWindowJumpList()
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        if (!TaskbarManager.IsPlatformSupported)
        {
            return;
        }
        
        Log.Information($"Updating Recent Jump List");

        var jumpList = JumpList.CreateJumpList();
        var exePath = Environment.ProcessPath;
        
        Log.Information($"Entry Assembly Location: {exePath}");
        
        var recentCategory = new JumpListCustomCategory("Recent");

        foreach (var Profile in GameDetection.GetRecentlyUsedProfiles(5))
        {
            var profileLink = new JumpListLink(exePath, Profile.Name)
            {
                Arguments = $"--launchProfile={Profile.FileID}"
            };

            recentCategory.AddJumpListItems(profileLink);
        }
        
        jumpList.AddCustomCategories(recentCategory);

        /* Windows refuses custom categories while the reader has recently opened items turned off,
         * which is theirs to decide and not something to fail a window close over. */
        try
        {
            jumpList.Refresh();

            Log.Information($"Updated Recent Jump List");
        }
        catch (UnauthorizedAccessException)
        {
            Log.Information("Skipped the jump list, Windows has recent items turned off");
        }
        catch (Exception exception)
        {
            Log.Warning($"Could not update the jump list: {exception.Message}");
        }
#endif
    }
}
