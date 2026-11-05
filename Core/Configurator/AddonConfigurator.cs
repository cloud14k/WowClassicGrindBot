using Core.Extensions;

using Game;

using SharedLib;

using Microsoft.Extensions.Logging;

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Core;

public sealed partial class AddonConfigurator
{
    private readonly ILogger<AddonConfigurator> logger;
    private readonly WowProcess process;

    public AddonConfig Config { get; init; }

    private const string DefaultAddonName = "DataToColor";
    private const string AddonSourcePath = @".\Addons\";

    private string AddonBasePath => Path.Join(process.Path, "Interface", "AddOns");

    private string DefaultAddonPath => Path.Join(AddonBasePath, DefaultAddonName);
    public string FinalAddonPath => Path.Join(AddonBasePath, Config.Title);

    public event Action? OnChange;

    public AddonConfigurator(ILogger<AddonConfigurator> logger, WowProcess process)
    {
        this.logger = logger;
        this.process = process;

        Config = AddonConfig.Load();
    }

    public bool Installed()
    {
        return GetInstallVersion() != null;
    }

    public bool IsDefault()
    {
        return Config.IsDefault();
    }

    public bool Validate()
    {
        if (string.IsNullOrEmpty(Config.Author))
        {
            logger.LogError("Config.Author - error - cannot be empty: '{Author}'", Config.Author);
            return false;
        }

        if (!string.IsNullOrEmpty(Config.Title))
        {
            // this will appear in the lua code so
            // special character not allowed
            // also numbers not allowed
            Config.Title = RegexTitle().Replace(Config.Title, string.Empty);
            Config.Title = new string(Config.Title.Where(char.IsLetterOrDigit).ToArray());
            Config.Title =
                Config.Title.Trim()
                .Replace(" ", "");

            if (Config.Title.Length == 0)
            {
                logger.LogError("Config.Title - error - use letters only: '{Title}'", Config.Title);
                return false;
            }

            // The title replaces Lua identifiers in the addon source. Lua names
            // cannot start with a digit even though digits are allowed later.
            if (!char.IsAsciiLetter(Config.Title[0]))
            {
                logger.LogError("Config.Title must begin with an ASCII letter: '{Title}'", Config.Title);
                return false;
            }

            Config.Command = Config.Title.Equals("Twinkle14k", StringComparison.OrdinalIgnoreCase)
                ? "tw14k"
                : Config.Title.Trim().ToLower();
        }
        else
        {
            logger.LogError("Config.Title - error - cannot be empty: '{Title}'", Config.Title);
            return false;
        }

        if (!int.TryParse(Config.CellSize, out int size))
        {
            logger.LogError("Config.CellSize - error - be a number: '{CellSize}'", Config.CellSize);
            return false;
        }
        else if (size < 1 || size > 9)
        {
            logger.LogError("Config.CellSize - error - must be, including between 1 and 9: '{CellSize}'", Config.CellSize);
            return false;
        }

        return true;
    }

    public void Install()
    {
        try
        {
            DeleteAddon();
            CopyAddonFiles();
            RenameAddon();
            MakeUnique();

            logger.LogInformation("Install - Success");
        }
        catch (Exception e)
        {
            LogInstallFailed(logger, e.Message);
        }
    }

    private void DeleteAddon()
    {
        if (Directory.Exists(DefaultAddonPath))
        {
            logger.LogInformation("DeleteAddon -> Default Addon Exists");
            Directory.Delete(DefaultAddonPath, true);
        }

        if (!string.IsNullOrEmpty(Config.Title) && Directory.Exists(FinalAddonPath))
        {
            logger.LogInformation("DeleteAddon -> Unique Addon Exists");
            Directory.Delete(FinalAddonPath, true);
        }
    }

    private void CopyAddonFiles()
    {
        try
        {
            CopyFolder("");
            logger.LogInformation("CopyAddonFiles - Success");
        }
        catch (Exception e)
        {
            logger.LogError(e.Message);

            // This only should be happen when running from IDE
            CopyFolder(".");
            logger.LogInformation("CopyAddonFiles - Success");
        }
    }

    private void CopyFolder(string parentFolder)
    {
        DirectoryCopy(Path.Join(parentFolder + AddonSourcePath), AddonBasePath, true);
    }

    private void RenameAddon()
    {
        string src = Path.Join(AddonBasePath, DefaultAddonName);
        if (src != FinalAddonPath)
            Directory.Move(src, FinalAddonPath);
    }

    private void MakeUnique()
    {
        BulkRename(FinalAddonPath, DefaultAddonName, Config.Title);
        SelectActiveToc();
        EditToc();
        EditMainLua();
        EditModulesLua();
    }

    /// <summary>
    /// WoW loads the TOC whose file name matches the addon directory. The source
    /// contains separate TOCs for modern Classic clients, but copying and renaming
    /// the legacy base TOC would leave (for example) alaFrame.toc at Interface
    /// 40300 on a Classic Era 1.15 client. In that case the addon directory exists
    /// and the version check passes, but WoW never loads the addon frames.
    /// </summary>
    private void SelectActiveToc()
    {
        string selectedName = IsModernClassicClient()
            ? $"{Config.Title}_Classic.toc"
            : $"{Config.Title}.toc";

        string selectedPath = Path.Join(FinalAddonPath, selectedName);
        string activePath = Path.Join(FinalAddonPath, $"{Config.Title}.toc");

        if (!File.Exists(selectedPath))
        {
            throw new FileNotFoundException(
                $"The addon TOC for client {process.FileVersion} was not found.",
                selectedPath);
        }

        if (!string.Equals(selectedPath, activePath, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selectedPath, activePath, overwrite: true);
        }

        logger.LogInformation(
            "Selected addon TOC {Toc} for client {ClientVersion}",
            selectedName, process.FileVersion);
    }

    private bool IsModernClassicClient()
    {
        if (StartupClientVersion.IsForeverProduct(process.ClientProduct))
        {
            return true;
        }

        Version version = process.FileVersion;

        return version switch
        {
            { Major: 1, Minor: >= 13 } => true,
            { Major: 2, Minor: >= 5 } => true,
            { Major: 3, Minor: >= 4 } => true,
            { Major: 4, Minor: >= 4 } => true,
            { Major: 5, Minor: >= 5 } => true,
            _ => false,
        };
    }

    private static void BulkRename(string folderPath, string match, string replacement)
    {
        if (string.IsNullOrEmpty(match))
            throw new ArgumentException("match must not be empty", nameof(match));

        DirectoryInfo dir = new(folderPath);

        foreach (var file in dir.EnumerateFiles())
        {
            var baseName = Path.GetFileNameWithoutExtension(file.Name);
            if (baseName is null || !baseName.Contains(match, StringComparison.Ordinal))
                continue;

            var ext = file.Extension;

            var newBaseName = baseName.Replace(match, replacement, StringComparison.Ordinal);

            var targetPath = Path.Combine(file.DirectoryName!, newBaseName + ext);

            if (string.Equals(file.FullName, targetPath, StringComparison.OrdinalIgnoreCase))
                continue;

            if (File.Exists(targetPath))
                throw new IOException($"Target file already exists: {targetPath}");

            file.MoveTo(targetPath);
        }
    }

    private void EditToc()
    {
        FileInfo[] files = new DirectoryInfo(FinalAddonPath).GetFiles("*.toc");
        foreach (var f in files)
        {
            string tocPath = f.FullName;
            string text =
                File.ReadAllText(tocPath)
                .Replace(DefaultAddonName, Config.Title)
                .Replace("Twinkle14k", Config.Title)
                .Replace("## Author: FreeHongKongMMO", "## Author: " + Config.Author);

            File.WriteAllText(tocPath, text);
        }
    }

    private void EditMainLua()
    {
        string mainLuaPath = Path.Join(FinalAddonPath, Config.Title + ".lua");
        string text =
            File.ReadAllText(mainLuaPath)
            .Replace(DefaultAddonName, Config.Title)
            .Replace("Twinkle14k", Config.Title)
            .Replace("tw14k", Config.Command)
            .Replace("TW14K", Config.Command);

        Regex cellSizeRegex = RegexCellSize();
        text = text.Replace(cellSizeRegex, "SIZE", Config.CellSize);

        File.WriteAllText(mainLuaPath, text);
    }

    private void EditModulesLua()
    {
        FileInfo[] files = new DirectoryInfo(FinalAddonPath).GetFiles();
        foreach (var f in files)
        {
            if (f.Extension.Contains("lua"))
            {
                string path = f.FullName;
                string text = File.ReadAllText(path);
                text = text.Replace(DefaultAddonName, Config.Title);
                text = text.Replace("Twinkle14k", Config.Title);
                // Replace slash commands (e.g., /tw14k -> /addonname, /tw14kflush -> /addonnameflush)
                text = text.Replace("/tw14k", "/" + Config.Command);

                File.WriteAllText(path, text);
            }
        }
    }

    public void Delete()
    {
        DeleteAddon();
        AddonConfig.Delete();

        OnChange?.Invoke();
    }

    public void Save()
    {
        Config.Save();

        OnChange?.Invoke();
    }

    private static void DirectoryCopy(string sourceDirName, string destDirName, bool copySubDirs)
    {
        // Get the subdirectories for the specified directory.
        DirectoryInfo dir = new DirectoryInfo(sourceDirName);

        if (!dir.Exists)
        {
            throw new DirectoryNotFoundException(
                "Source directory does not exist or could not be found: "
                + sourceDirName);
        }

        DirectoryInfo[] dirs = dir.GetDirectories();

        // If the destination directory doesn't exist, create it.       
        Directory.CreateDirectory(destDirName);

        // Get the files in the directory and copy them to the new location.
        FileInfo[] files = dir.GetFiles();
        foreach (FileInfo file in files)
        {
            string tempPath = Path.Combine(destDirName, file.Name);
            file.CopyTo(tempPath, true);
        }

        // If copying subdirectories, copy them and their contents to new location.
        if (copySubDirs)
        {
            foreach (DirectoryInfo subdir in dirs)
            {
                string tempPath = Path.Combine(destDirName, subdir.Name);
                DirectoryCopy(subdir.FullName, tempPath, copySubDirs);
            }
        }
    }

    public bool UpdateAvailable()
    {
        if (Config.IsDefault())
            return false;

        Version? repo = GetRepoVerion();
        Version? installed = GetInstallVersion();

        return installed != null && repo != null && repo > installed;
    }

    public Version? GetRepoVerion()
    {
        Version? repo = null;
        try
        {
            repo = GetVersion(Path.Join(AddonSourcePath, DefaultAddonName), DefaultAddonName);

            if (repo == null)
            {
                repo = GetVersion(Path.Join("." + AddonSourcePath, DefaultAddonName), DefaultAddonName);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e.Message);
        }
        return repo;
    }

    public Version? GetInstallVersion()
    {
        return GetVersion(FinalAddonPath, Config.Title);
    }

    private static Version? GetVersion(string path, string fileName)
    {
        string tocPath = Path.Join(path, fileName + ".toc");

        if (!File.Exists(tocPath))
            return null;

        string begin = "## Version: ";
        string? line = File
            .ReadLines(tocPath)
            .SkipWhile(line => !line.StartsWith(begin))
            .FirstOrDefault();

        string? versionStr = line?.Split(begin)[1];
        return Version.TryParse(versionStr, out Version? version) ? version : null;
    }

    [LoggerMessage(
        EventId = 100,
        Level = LogLevel.Information,
        Message = "Install - Failed\n{Message}")]
    static partial void LogInstallFailed(ILogger logger, string message);

    [GeneratedRegex(@"[^\u0000-\u007F]+")]
    private static partial Regex RegexTitle();

    [GeneratedRegex(@"^local CELL_SIZE = (?<SIZE>[0-9]+)", RegexOptions.Multiline)]
    private static partial Regex RegexCellSize();
}
