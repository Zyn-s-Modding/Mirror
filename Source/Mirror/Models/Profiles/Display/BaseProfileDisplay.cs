using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using CommunityToolkit.Mvvm.ComponentModel;

using CUE4Parse.UE4.Objects.Core.Misc;

using Mirror.Resources.Framework.Base;

namespace Mirror.Models.Profiles.Display;

public partial class BaseProfileDisplay : BaseProfile {
    [ObservableProperty] private ProfileDisplay _display;

    [JsonIgnore] protected bool EnableDisplayLinks = false;
    
    protected BaseProfileDisplay()
    {
        _display = new ProfileDisplay(this);
    }
    
    [JsonIgnore] protected string SavedFilePath => Path.Combine(ProfilesFolder.ToString(), FileName);

    public void Reload()
    {
        if (!EnableDisplayLinks) return;
        
        Display.Reload();
    }

    protected override void ArchiveDirectoryChanged()
    {
        if (!EnableDisplayLinks) return;
        
        Display.Profile = this;
        Display.Splash.Profile = this;
        
        Display.ReloadOnlySplash();
        OnPropertyChanged(nameof(Display));
    }
    
    protected override void NameChanged()
    {
        if (!EnableDisplayLinks) return;
        
        Display.Profile = this;
        Display.Splash.Profile = this;
        
        Display.ReloadOnlyAbbreviation();
    }

    /* Helper */
    public string FindContentFolder()
    {
        if (ArchiveDirectory is null) return null!;
        
        var index = ArchiveDirectory.IndexOf("Content", StringComparison.OrdinalIgnoreCase);
        if (index > 0) return ArchiveDirectory[..(index + "Content".Length)];
        
        var contentPath = Path.Combine(ArchiveDirectory, "Content");

        return Directory.Exists(contentPath) ? contentPath : ArchiveDirectory;
    }
    
    /* Used to display existing Pak Files.
     *
     * Read back from the file as well as written to it. With only the protected setter the
     * serializer writes the list and skips it on the way in, so every profile came up with an
     * empty one, and the save every profile gets at startup (GameDetection.PostDetection) wrote
     * that empty list over the one on disk for each profile that wasn't the one being opened. */
    [JsonInclude]
    public List<BasePakFileEntry> PakFileEntries { get; protected set; } = [];

    protected List<BasePakFileEntry> GetPakFiles()
    {
        if (Provider is null)
        {
            return [];
        }

        var filter = new Regex(@"^(?!global|pakchunk.+(optional|ondemand)-).+\.(pak|utoc)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var seenGuids = new HashSet<FGuid> { ZERO_GUID };
        var result = new List<BasePakFileEntry>();

        foreach (var vfs in Provider.UnloadedVfs)
        {
            if (!filter.IsMatch(vfs.Name))
            {
                continue;
            }

            if (vfs.EncryptionKeyGuid == ZERO_GUID || !seenGuids.Add(vfs.EncryptionKeyGuid))
            {
                continue;
            }

            result.Add(new BasePakFileEntry
            {
                FileName = vfs.Name,
                Guid = vfs.EncryptionKeyGuid.ToString()
            });
        }

        return result;
    }
}
