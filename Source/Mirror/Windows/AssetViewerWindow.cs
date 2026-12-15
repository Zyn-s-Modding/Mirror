using System;
using System.Collections.Generic;
using System.IO;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;

using Serilog;

using Mirror.Controls.Graph;
using Mirror.Controls.Json;
using Mirror.Framework.Models;
using Mirror.Models.Graphs;
using Mirror.Resources.Framework.Base;
using Mirror.WindowModels;

namespace Mirror.Windows;

/* ~~~ AssetViewerWindow ~~~
 * An asset opened from the browser. One window per asset: opening one that is already open brings
 * that window forward instead. */
public partial class AssetViewerWindow : WindowBase<AssetViewerWindowModel>
{
    private static readonly Dictionary<string, AssetViewerWindow> OpenWindows = new(StringComparer.OrdinalIgnoreCase);

    private readonly JsonEditor.Session jsonSession;
    private readonly BaseProvider? provider;

    public AssetViewerWindowModel WM => WindowModel;

    /* For the designer */
    public AssetViewerWindow() : this(new AssetViewerWindowModel(), null)
    {
    }

    private AssetViewerWindow(AssetViewerWindowModel model, BaseProvider? provider) : base(model, initializeModel: false)
    {
        this.provider = provider;

        InitializeComponent();

        DataContext = WindowModel;

        jsonSession = JsonEditor.Install(JsonView);

        WindowModel.JsonReady += ShowJson;
        WindowModel.FocusRequested += node => Canvas.FocusNode(node);

        Canvas.TextureLoader = LoadTexture;
        Canvas.NodeDoubleClicked += (_, node) => OpenNode(node);
        Canvas.PropertyChanged += OnCanvasChanged;

        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.D1, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control),
            Command = WindowModel.ShowJsonCommand
        });

        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.D2, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control),
            Command = WindowModel.ShowGraphCommand
        });

        Opened += async (_, _) => await WindowModel.LoadAsync();
    }

    public static void Open(BaseProvider provider, string path)
    {
        if (OpenWindows.TryGetValue(path, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;

            existing.Activate();

            return;
        }

        var window = new AssetViewerWindow(new AssetViewerWindowModel(provider, path), provider);

        OpenWindows[path] = window;
        window.Closed += (_, _) => OpenWindows.Remove(path);

        window.Show();
    }

    private void ShowJson()
    {
        try
        {
            JsonEditor.Show(JsonView, jsonSession, WindowModel.JsonText ?? string.Empty);
        }
        catch (Exception exception)
        {
            /* The graph doesn't depend on the text view, so it stays usable */
            Log.Warning(exception, "Asset viewer could not show the json of {Path}", WindowModel.Path);
        }
    }

    private void OnCanvasChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == GraphCanvas.ZoomProperty)
        {
            WindowModel.ZoomLabel = $"{Math.Round(Canvas.Zoom * 100):0}%";
        }
        else if (e.Property == GraphCanvas.SelectedNodeProperty)
        {
            WindowModel.SelectedNode = Canvas.SelectedNode;
        }
    }

    /* Double clicking a node that stands for another asset (a function call) opens that asset;
     * any other node shows the json it was read from */
    private void OpenNode(GraphNode node)
    {
        if (node.ReferencedAsset is { } reference && provider is not null)
        {
            if (ResolvePackage(provider, reference) is { } path)
            {
                Open(provider, path);
            }
            else
            {
                WindowModel.Flash($"{reference[(reference.LastIndexOf('/') + 1)..]} isn't in this build");
            }

            return;
        }

        ShowExport(node.ExportIndex);
    }

    /* "/Game/Folder/Asset" as the file the provider has it under, without its extension, which is
     * how the browser names assets */
    private static string? ResolvePackage(BaseProvider provider, string packagePath)
    {
        foreach (var extension in new[] { ".uasset", ".umap" })
        {
            var candidate = provider.FixPath(packagePath + extension);

            if (provider.Files.TryGetValue(candidate, out var file))
            {
                var full = file.Path;

                return full[..^extension.Length];
            }
        }

        return null;
    }

    /* The json of the export a node was read from, reached by double clicking the node */
    private void ShowExport(int index)
    {
        if (index < 0 || JsonView.Document is not { } document) return;

        WindowModel.ShowJson();

        Dispatcher.UIThread.Post(() =>
        {
            /* Each export starts a line of its own, indented once inside the array */
            var found = -1;

            for (var number = 1; number <= document.LineCount; number++)
            {
                var line = document.GetLineByNumber(number);
                if (line.Length != 3 || document.GetText(line.Offset, line.Length) != "  {") continue;

                if (++found != index) continue;

                JsonView.ScrollTo(number, 0);
                JsonView.TextArea.Caret.Line = number;
                JsonView.Select(line.Offset, line.Length);
                JsonView.TextArea.Focus();

                break;
            }
        }, DispatcherPriority.Background);
    }

    /* A texture sample's preview, the texture itself at a size worth drawing */
    private Bitmap? LoadTexture(string packagePath)
    {
        if (provider is null) return null;

        var name = packagePath[(packagePath.LastIndexOf('/') + 1)..];

        try
        {
            if (!provider.TryLoadPackageObject<UTexture>($"{packagePath}.{name}", out var texture) || texture is null) return null;

            var decoded = texture.Decode(256, new ExportOptions());
            if (decoded is null) return null;

            var png = decoded.Encode(new ExportOptions(textureFormat: ETextureFormat.Png, exportHdrTexturesAsHdr: false), out _);

            return new Bitmap(new MemoryStream(png));
        }
        catch (Exception exception)
        {
            Log.Debug("Asset viewer could not preview {Texture}: {Message}", packagePath, exception.Message);

            return null;
        }
    }

    private void ZoomIn(object? sender, RoutedEventArgs e) => Canvas.ZoomBy(1.25);

    private void ZoomOut(object? sender, RoutedEventArgs e) => Canvas.ZoomBy(0.8);

    private void ResetZoom(object? sender, RoutedEventArgs e) => Canvas.ResetZoom();

    private void FitGraph(object? sender, RoutedEventArgs e) => Canvas.FitToView();
}
