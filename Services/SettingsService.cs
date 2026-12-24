using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LocalAiServer.Models;

namespace LocalAiServer.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string SettingsDirectory => AppContext.BaseDirectory;

    public static string SettingsFile => Path.Combine(SettingsDirectory, "LocalAiServer.json");

    /// <summary>Default models folder name, next to the exe (the runtime directory).</summary>
    public const string DefaultModelsFolderName = "Models";

    /// <summary>Default engine-install folder name, next to the exe.</summary>
    public const string DefaultEnginesFolderName = "Engines";

    /// <summary>Default reference-material folder name, next to the exe.</summary>
    public const string DefaultResourcesFolderName = "Resources";

    /// <summary>Default training folder name, next to the exe (skills/ and reflections/ live under it).</summary>
    public const string DefaultTrainingFolderName = "Training";

    /// <summary>Default log export folder name, next to the exe.</summary>
    public const string DefaultLogFolderName = "Log";

    /// <summary>Default artifact folder name, next to the exe.</summary>
    public const string DefaultArtifactsFolderName = "Artifacts";

    /// <summary>
    /// Resolves a stored/UI folder value against the runtime directory (the exe
    /// folder): relative values like "Models" or "Resources" become absolute
    /// paths under <see cref="SettingsDirectory"/>, rooted values are kept as-is.
    /// </summary>
    public static string ResolveRuntimePath(string? path)
    {
        var trimmed = (path ?? "").Trim().Trim('"');
        if (trimmed.Length == 0) return trimmed;

        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(SettingsDirectory, trimmed));
    }

    /// <summary>
    /// Resolves a persisted folder value for startup: empty values and malformed
    /// hand-edited values (null characters, overlong paths, unsupported syntax)
    /// fall back to the named runtime default instead of preventing startup.
    /// </summary>
    internal static string ResolveFolderForLoad(string? path, string defaultFolderName)
    {
        var defaultPath = ResolveRuntimePath(defaultFolderName);
        if (string.IsNullOrWhiteSpace(path)) return defaultPath;

        try
        {
            var resolved = ResolveRuntimePath(path);
            return resolved.Length == 0 ? defaultPath : resolved;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return defaultPath;
        }
    }

    /// <summary>
    /// Form stored in the settings JSON: paths under the runtime directory are
    /// stored relative ("Models", "Engines", "Resources", …) so the settings file stays
    /// portable when the app folder moves; custom paths elsewhere stay absolute.
    /// </summary>
    public static string ToStoredPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path ?? "";

        var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : null;
        if (full is null) return path.Trim();

        var relative = Path.GetRelativePath(SettingsDirectory, full);
        if (relative == "." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Path.IsPathRooted(relative))
        {
            return full;
        }

        return relative;
    }

    /// <summary>
    /// Form shown in the settings inputs: the runtime-relative name ("Models",
    /// "Engines", "Resources") for folders under the app folder, the full path otherwise.
    /// </summary>
    public static string DisplayPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? path ?? "" : ToStoredPath(ResolveRuntimePath(path));

    public AppSettings Settings { get; private set; } = new();

    /// <summary>
    /// Last resolved Training folder (a separate root). ResourceStore checks this so even a
    /// custom Training folder placed under Resources is never indexed.
    /// </summary>
    public static string CurrentTrainingFolder { get; private set; } = ResolveRuntimePath(DefaultTrainingFolderName);

    public AppSettings Load()
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(SettingsFile))
            {
                loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFile), JsonOptions);
            }
        }
        catch
        {
            // Corrupt settings should never prevent the app from starting.
            loaded = null;
        }

        var settings = loaded ?? new AppSettings();
        var changed = loaded is null;

        if (string.IsNullOrWhiteSpace(settings.ModelsFolder))
        {
            settings.ModelsFolder = DefaultModelsFolderName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.EnginesFolder))
        {
            settings.EnginesFolder = DefaultEnginesFolderName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.ResourcesFolder))
        {
            settings.ResourcesFolder = DefaultResourcesFolderName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.TrainingFolder))
        {
            settings.TrainingFolder = DefaultTrainingFolderName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.LogFolder))
        {
            settings.LogFolder = DefaultLogFolderName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.ArtifactsFolder))
        {
            settings.ArtifactsFolder = DefaultArtifactsFolderName;
            changed = true;
        }

        // Folder settings are stored relative to the runtime directory by default
        // ("Models", "Engines", "Resources") and resolved to absolute here so the whole app
        // works with real paths; Save() writes the relative form back. An absolute
        // path under the app folder migrates to the relative form on this load.
        var modelsStored = settings.ModelsFolder.Trim();
        settings.ModelsFolder = ResolveFolderForLoad(settings.ModelsFolder, DefaultModelsFolderName);
        if (!string.Equals(ToStoredPath(settings.ModelsFolder), modelsStored, StringComparison.OrdinalIgnoreCase))
        {
            changed = true;
        }

        var enginesStored = settings.EnginesFolder.Trim();
        settings.EnginesFolder = ResolveFolderForLoad(settings.EnginesFolder, DefaultEnginesFolderName);
        if (!string.Equals(ToStoredPath(settings.EnginesFolder), enginesStored, StringComparison.OrdinalIgnoreCase))
        {
            changed = true;
        }

        var resourcesStored = settings.ResourcesFolder.Trim();
        settings.ResourcesFolder = ResolveFolderForLoad(settings.ResourcesFolder, DefaultResourcesFolderName);
        if (!string.Equals(ToStoredPath(settings.ResourcesFolder), resourcesStored, StringComparison.OrdinalIgnoreCase))
        {
            changed = true;
        }

        changed |= NormalizeTrainingFolder(settings);

        var logFolderStored = settings.LogFolder.Trim();
        settings.LogFolder = ResolveFolderForLoad(settings.LogFolder, DefaultLogFolderName);
        if (!string.Equals(ToStoredPath(settings.LogFolder), logFolderStored, StringComparison.OrdinalIgnoreCase))
        {
            changed = true;
        }

        var artifactsFolderStored = settings.ArtifactsFolder.Trim();
        settings.ArtifactsFolder = ResolveFolderForLoad(settings.ArtifactsFolder, DefaultArtifactsFolderName);
        if (!string.Equals(ToStoredPath(settings.ArtifactsFolder), artifactsFolderStored, StringComparison.OrdinalIgnoreCase))
        {
            changed = true;
        }

        var comfyWorkflowStored = (settings.ComfyUiWorkflowJsonPath ?? "").Trim();
        if (comfyWorkflowStored.Length == 0)
        {
            if (settings.ComfyUiWorkflowJsonPath is not null)
            {
                if (settings.ComfyUiWorkflowJsonPath.Length != 0)
                {
                    changed = true;
                }
            }
            settings.ComfyUiWorkflowJsonPath = "";
        }
        else
        {
            try
            {
                var resolvedWorkflow = ResolveRuntimePath(comfyWorkflowStored);
                settings.ComfyUiWorkflowJsonPath = resolvedWorkflow;
                if (!string.Equals(ToStoredPath(resolvedWorkflow), comfyWorkflowStored, StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                settings.ComfyUiWorkflowJsonPath = "";
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(settings.ComfyUiBaseUrl))
        {
            settings.ComfyUiBaseUrl = "http://127.0.0.1:8188";
            changed = true;
        }
        else
        {
            var comfyBaseUrl = settings.ComfyUiBaseUrl.Trim();
            if (!string.Equals(settings.ComfyUiBaseUrl, comfyBaseUrl, StringComparison.Ordinal))
            {
                settings.ComfyUiBaseUrl = comfyBaseUrl;
                changed = true;
            }
        }

        changed |= NormalizeImageGenSettings(settings);

        // The old self-signed HTTPS checkbox is gone: network chat is always HTTPS
        // (local CA) and LAN-accessible, so migrate older saved settings that turned
        // either option off.
        if (!settings.WebChatUseHttps)
        {
            settings.WebChatUseHttps = true;
            changed = true;
        }
        if (settings.WebChatLoopbackOnly)
        {
            settings.WebChatLoopbackOnly = false;
            changed = true;
        }
        if (!settings.AllowBrowserPcRead)
        {
            settings.AllowBrowserPcRead = true;
            changed = true;
        }

        // A models folder that doesn't exist on this machine (the engine/models
        // were moved into the runtime Models folder, or the old folder was
        // deleted) can't anchor detection, so fall back to the runtime default
        // BEFORE detecting, otherwise a Basalt install that moved into Models
        // together with its models would be missed until a manual Re-check.
        if (!Directory.Exists(settings.ModelsFolder))
        {
            settings.ModelsFolder = ResolveRuntimePath(DefaultModelsFolderName);
            changed = true;
        }

        // Keep a missing engine-install folder on the current default too, so
        // engine detection below searches the default Engines folder.
        if (!Directory.Exists(settings.EnginesFolder))
        {
            settings.EnginesFolder = ResolveRuntimePath(DefaultEnginesFolderName);
            changed = true;
        }

        // Discover installed engines once (PATH / models folder / common locations);
        // there is no executable picker in the UI. The persisted choice wins when installed.
        var pathsBefore = (settings.BasaltExePath, settings.LlamaExePath, settings.StrataExePath);
        var detected = EngineCatalog.Detect(settings);
        var strataPath = StrataLocator.FindStrata(settings.EnginesFolder, settings.StrataExePath);
        if (!string.IsNullOrWhiteSpace(strataPath))
        {
            settings.StrataExePath = strataPath;
        }
        if (pathsBefore != (settings.BasaltExePath, settings.LlamaExePath, settings.StrataExePath))
        {
            changed = true;
        }

        if (detected.Count > 0 &&
            (!Enum.TryParse<EngineKind>(settings.EngineKind, out var selected) || !detected.Contains(selected)))
        {
            var choices = EngineCatalog.SelectableEngines(detected);
            settings.EngineKind = (EngineCatalog.RecommendEngine(choices, PcHardware.Detect()) ?? detected[0]).ToString();
            changed = true;
        }
        else if (detected.Count == 0 && string.IsNullOrWhiteSpace(settings.EngineKind))
        {
            settings.EngineKind = EngineKind.Basalt.ToString();
            changed = true;
        }

        // Cross-machine portability: the settings file travels with the exe between
        // PCs (strong workstation <-> laptop), so persisted absolute
        // paths from the other machine may not exist here. Paths that don't exist on
        // this machine are reset instead of silently pointing at nothing, a folder
        // that is not there cannot be in use (re-point it in Settings if it was on a
        // removable drive). Engine exe paths are cleared too; Detect has already
        // re-validated them above and re-discovers real installs on this machine.
        if (!string.IsNullOrWhiteSpace(settings.BasaltExePath) && !File.Exists(settings.BasaltExePath))
        {
            settings.BasaltExePath = "";
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(settings.LlamaExePath) && !File.Exists(settings.LlamaExePath))
        {
            settings.LlamaExePath = "";
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(settings.StrataExePath) && !File.Exists(settings.StrataExePath))
        {
            settings.StrataExePath = "";
            changed = true;
        }

        if (!Directory.Exists(settings.ModelsFolder))
        {
            settings.ModelsFolder = ResolveRuntimePath(DefaultModelsFolderName);
            changed = true;
        }

        if (!Directory.Exists(settings.EnginesFolder))
        {
            settings.EnginesFolder = ResolveRuntimePath(DefaultEnginesFolderName);
            changed = true;
        }

        if (!Directory.Exists(settings.ResourcesFolder))
        {
            settings.ResourcesFolder = ResolveRuntimePath(DefaultResourcesFolderName);
            changed = true;
        }

        // Last model: keep it only while the file exists on this machine (a saved
        // path carried over from another PC is meaningless here).
        if (!string.IsNullOrWhiteSpace(settings.LastModelPath) &&
            !File.Exists(settings.LastModelPath))
        {
            settings.LastModelPath = "";
            changed = true;
        }

        // Settings-reset recovery: when the settings JSON is lost (Clean deletes it),
        // ModelsFolder falls back to the empty default Models next to the exe and the
        // model picker comes up empty even though the .basalt model sits next to the
        // Basalt install (e.g. C:\Development\AiModel). Adopt that folder in that
        // case only, an explicitly configured, non-empty models folder is never moved.
        if (detected.Contains(EngineKind.Basalt) &&
            !string.IsNullOrWhiteSpace(settings.BasaltExePath))
        {
            var exeDir = Path.GetDirectoryName(settings.BasaltExePath) ?? "";
            var installRoot = Path.GetFileName(exeDir).Equals("bin", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(exeDir) ?? exeDir
                : exeDir;
            var candidate = Path.GetDirectoryName(installRoot) ?? "";

            var defaultModelsFolder = ResolveRuntimePath(DefaultModelsFolderName);
            var currentIsDefaultOrMissing =
                string.Equals(settings.ModelsFolder, defaultModelsFolder, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(settings.ModelsFolder);

            if (currentIsDefaultOrMissing &&
                !string.IsNullOrWhiteSpace(candidate) &&
                !HasTopLevelBasaltModel(settings.ModelsFolder) &&
                HasTopLevelBasaltModel(candidate))
            {
                settings.ModelsFolder = candidate;
                changed = true;
            }
        }

        changed |= NormalizeQuickChatHotkey(settings);
        changed |= NormalizeBasaltKvFormat(settings);
        changed |= NormalizeVisionSettings(settings);

        var normalizedTheme = ThemeCatalog.Normalize(settings.Theme);
        if (!string.Equals(settings.Theme, normalizedTheme, StringComparison.Ordinal))
        {
            settings.Theme = normalizedTheme;
            changed = true;
        }

        // The port is auto-detected (no editable UI field): always the selected engine's default.
        var defaultPort = EngineCatalog.Get(settings.EngineKindValue).DefaultPort;
        if (settings.Port != defaultPort)
        {
            settings.Port = defaultPort;
            changed = true;
        }

        // Network chat port: must be usable and must not clash with the engine port.
        if (settings.WebChatPort is < 1 or > 65535)
        {
            settings.WebChatPort = 8081;
            changed = true;
        }
        else if (settings.WebChatPort == defaultPort)
        {
            settings.WebChatPort = defaultPort + 1;
            changed = true;
        }

        // Remote AI source: normalize the profile (unknown/hand-edited values fall back
        // to Local + the Gemini preset). A stored base URL is kept as entered unless
        // it is empty/missing, in which case the provider preset fills it.
        if (!string.Equals(settings.AiSource, "Local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.AiSource, "Remote", StringComparison.OrdinalIgnoreCase))
        {
            settings.AiSource = "Local";
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(settings.RemoteProvider))
        {
            settings.RemoteProvider = "Gemini";
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(settings.RemoteBaseUrl))
        {
            settings.RemoteBaseUrl = RemoteProviderCatalog.DefaultBaseUrl(settings.RemoteProvider);
            changed = true;
        }
        settings.RemoteModel = (settings.RemoteModel ?? "").Trim();
        settings.RemoteModelCache ??= new System.Collections.Generic.List<string>();

        var localApiToken = (settings.LocalApiToken ?? "").Trim();
        if (!string.Equals(settings.LocalApiToken, localApiToken, StringComparison.Ordinal))
        {
            settings.LocalApiToken = localApiToken;
            changed = true;
        }

        // Keep a stock system prompt in step with the current default; a custom prompt is left alone.
        if (string.IsNullOrWhiteSpace(settings.SystemPrompt) || settings.SystemPromptIsDefault)
        {
            if (!string.Equals(settings.SystemPrompt, AppSettings.DefaultSystemPrompt, StringComparison.Ordinal))
            {
                settings.SystemPrompt = AppSettings.DefaultSystemPrompt;
                changed = true;
            }
        }

        changed |= NormalizeNumericSettings(settings);

        // The default runtime folders (Models, Engines, Resources) are deliberately NOT
        // created on startup: a missing folder just shows as an empty picker
        // (RefreshModels / ReloadAsync already handle that), and the models
        // folder can be created on demand via its "Open folder" button.

        // The Training folder is the exception: it is a separate root (never indexed by
        // ResourceStore), so create it with its skills/reflections layout when missing.
        settings.TrainingFolder = EnsureTrainingFolder(settings.TrainingFolder);
        CurrentTrainingFolder = settings.TrainingFolder;

        // The Log folder is where exports point by default; create it when missing so a
        // Save dialog can always open there (best effort, never blocks startup).
        settings.LogFolder = EnsureLogFolder(settings.LogFolder);

        PcTools.ApplyVisionSettings(settings.VisionMode, settings.VisionOverviewMaxSide);
        Settings = settings;

        if (changed)
        {
            Save();
        }

        return settings;
    }

    public void Save()
    {
        PcTools.ApplyVisionSettings(Settings.VisionMode, Settings.VisionOverviewMaxSide);
        // Folder settings are kept absolute in memory but stored relative to the
        // runtime directory when they live under it ("Models", "Engines", "Resources"),
        // so the settings file follows the app folder between PCs/locations.
        var modelsFolder = Settings.ModelsFolder;
        var enginesFolder = Settings.EnginesFolder;
        var resourcesFolder = Settings.ResourcesFolder;
        var trainingFolder = Settings.TrainingFolder;
        var logFolder = Settings.LogFolder;
        var artifactsFolder = Settings.ArtifactsFolder;
        var comfyWorkflowJsonPath = Settings.ComfyUiWorkflowJsonPath;
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            Settings.ModelsFolder = ToStoredPath(modelsFolder);
            Settings.EnginesFolder = ToStoredPath(enginesFolder);
            Settings.ResourcesFolder = ToStoredPath(resourcesFolder);
            Settings.TrainingFolder = ToStoredPath(trainingFolder);
            Settings.LogFolder = ToStoredPath(logFolder);
            Settings.ArtifactsFolder = ToStoredPath(artifactsFolder);
            Settings.ComfyUiWorkflowJsonPath = ToStoredPath(comfyWorkflowJsonPath);
            var json = JsonSerializer.Serialize(Settings, JsonOptions);
            var temp = SettingsFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsFile, overwrite: true);
        }
        catch
        {
            // Saving settings is best effort; the app keeps working with in-memory values.
        }
        finally
        {
            Settings.ModelsFolder = modelsFolder;
            Settings.EnginesFolder = enginesFolder;
            Settings.ResourcesFolder = resourcesFolder;
            Settings.TrainingFolder = trainingFolder;
            Settings.LogFolder = logFolder;
            Settings.ArtifactsFolder = artifactsFolder;
            Settings.ComfyUiWorkflowJsonPath = comfyWorkflowJsonPath;
        }
    }

    /// <summary>
    /// Resolves the Log folder against the runtime directory (empty/malformed values fall
    /// back to the default Log folder) and creates it when missing. Returns the absolute path.
    /// </summary>
    public static string EnsureLogFolder(string? folder)
    {
        var resolved = ResolveFolderForLoad(folder, DefaultLogFolderName);
        try { Directory.CreateDirectory(resolved); }
        catch { /* best effort: export dialogs still open on the desktop fallback */ }
        return resolved;
    }

    /// <summary>Previous stock quick-chat defaults that migrate to the current default.</summary>
    private static readonly string[] LegacyDefaultHotkeys = ["Ctrl+Shift+S", "Ctrl+Win+Tab"];

    /// <summary>
    /// Fixes the stored quick-chat hotkey in place and returns true iff it changed:
    /// a missing or unparseable value falls back to the default, and settings that
    /// still match either previous stock default (Ctrl+Shift+S or Ctrl+Win+Tab) migrate
    /// to the current default. Matching is by modifiers+key, so an equivalent spelling
    /// migrates too; an explicitly empty (disabled) or unrelated custom value is kept.
    /// </summary>
    internal static bool NormalizeQuickChatHotkey(AppSettings settings)
    {
        if (settings.QuickChatHotkey is null)
        {
            settings.QuickChatHotkey = HotkeyGesture.DefaultGesture;
            return true;
        }

        // An explicitly empty value means the user disabled the hotkey and is kept.
        if (settings.QuickChatHotkey.Trim().Length == 0)
        {
            return false;
        }

        if (!HotkeyGesture.TryParse(settings.QuickChatHotkey, out var storedModifiers, out var storedKey))
        {
            settings.QuickChatHotkey = HotkeyGesture.DefaultGesture;
            return true;
        }

        foreach (var legacyGesture in LegacyDefaultHotkeys)
        {
            if (HotkeyGesture.TryParse(legacyGesture, out var legacyModifiers, out var legacyKey) &&
                storedModifiers == legacyModifiers && storedKey == legacyKey)
            {
                settings.QuickChatHotkey = HotkeyGesture.DefaultGesture;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Migrates the legacy ComfyUiEnabled toggle (true with a blank provider becomes
    /// "comfyui" and the legacy flag is cleared), retires the removed Gemini selection
    /// (maps to Off), and canonicalizes the generic image generation settings: the
    /// provider is trimmed and lowercased, "none" and blank become "", and unknown
    /// non-empty provider ids are preserved so the tool can report them. Base URL and
    /// model are trimmed. Returns true iff anything changed.
    /// </summary>
    internal static bool NormalizeImageGenSettings(AppSettings settings)
    {
        var changed = false;
        var providerRaw = (settings.ImageGenProvider ?? "").Trim().ToLowerInvariant();
        if (settings.ComfyUiEnabled)
        {
            if (providerRaw.Length == 0)
            {
                providerRaw = "comfyui";
            }

            settings.ComfyUiEnabled = false;
            changed = true;
        }

        var provider = providerRaw is "none" or "gemini" ? "" : providerRaw;
        if (!string.Equals(settings.ImageGenProvider, provider, StringComparison.Ordinal))
        {
            settings.ImageGenProvider = provider;
            changed = true;
        }

        var baseUrl = (settings.ImageGenBaseUrl ?? "").Trim();
        if (!string.Equals(settings.ImageGenBaseUrl, baseUrl, StringComparison.Ordinal))
        {
            settings.ImageGenBaseUrl = baseUrl;
            changed = true;
        }

        var model = (settings.ImageGenModel ?? "").Trim();
        if (!string.Equals(settings.ImageGenModel, model, StringComparison.Ordinal))
        {
            settings.ImageGenModel = model;
            changed = true;
        }

        settings.ImageGenModelCache ??= new System.Collections.Generic.List<string>();

        return changed;
    }

    /// <summary>
    /// Canonicalizes the vision settings: VisionMode becomes "OverviewZoom" (default)
    /// or "NativeFullMonitor", and VisionOverviewMaxSide is clamped to 320-8192
    /// (falling back to the 1280 default). Returns true iff anything changed.
    /// </summary>
    internal static bool NormalizeVisionSettings(AppSettings settings)
    {
        var changed = false;
        var mode = string.Equals(settings.VisionMode?.Trim(), AppSettings.VisionModeNativeFullMonitor,
            StringComparison.OrdinalIgnoreCase)
            ? AppSettings.VisionModeNativeFullMonitor
            : AppSettings.VisionModeOverviewZoom;
        if (!string.Equals(settings.VisionMode, mode, StringComparison.Ordinal))
        {
            settings.VisionMode = mode;
            changed = true;
        }
        if (settings.VisionOverviewMaxSide is < 320 or > 8192)
        {
            settings.VisionOverviewMaxSide = AppSettings.DefaultVisionOverviewMaxSide;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// The manual KV-cache format choice was removed: Basalt always runs int8, which
    /// its docs recommend for both MoE packs and dense STQ packs (quality-preserving).
    /// Older saved "nvfp4" values migrate back to "int8". Returns true iff changed.
    /// </summary>
    internal static bool NormalizeBasaltKvFormat(AppSettings settings)
    {
        if (string.Equals(settings.BasaltKvFormat, AppSettings.BasaltKvInt8, StringComparison.Ordinal))
        {
            return false;
        }

        settings.BasaltKvFormat = AppSettings.BasaltKvInt8;
        return true;
    }

    /// <summary>
    /// Resolves the Training folder against the runtime directory (empty/malformed values
    /// fall back to the default Training folder) and returns true iff the stored form changed.
    /// </summary>
    internal static bool NormalizeTrainingFolder(AppSettings settings)
    {
        var stored = (settings.TrainingFolder ?? "").Trim();
        var resolved = ResolveFolderForLoad(settings.TrainingFolder, DefaultTrainingFolderName);
        settings.TrainingFolder = resolved;
        return !string.Equals(ToStoredPath(resolved), stored, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates the Training folder and its Skills/ and Reflections/ subfolders when missing
    /// (migrating legacy lowercase folders on first run). Never touches ResourceStore's
    /// index: Training is a separate root. Best effort so a folder that cannot be created
    /// never prevents startup. Returns the resolved path.
    /// </summary>
    public static string EnsureTrainingFolder(string? folder)
    {
        var resolved = ResolveFolderForLoad(folder, DefaultTrainingFolderName);
        CurrentTrainingFolder = resolved;
        try
        {
            TrainingStore.EnsureFolderLayout(resolved);
        }
        catch
        {
            // Best effort: the app keeps working even if the folder cannot be created.
        }

        return resolved;
    }

    /// <summary>
    /// Snaps a Max context value to the fixed 8K..256K dropdown choices: below 8K
    /// becomes 8K, above 256K becomes 256K, and values in between go to the nearest
    /// choice (ties pick the lower, more conservative option).
    /// </summary>
    internal static int SnapToSelectableContextOption(int value) =>
        SnapToOption(value, AppSettings.SelectableContextOptions);

    /// <summary>
    /// Snaps a Max tokens value to the fixed 1K..16K dropdown choices (nearest, ties
    /// lower). The legacy -1 ("unlimited") value maps to the largest fixed choice.
    /// </summary>
    internal static int SnapToSelectableMaxTokensOption(int value)
    {
        if (value == -1) return AppSettings.SelectableMaxTokensOptions[^1];
        return SnapToOption(value, AppSettings.SelectableMaxTokensOptions);
    }

    internal static int SnapDownToSelectableMaxTokensOption(int value)
    {
        var option = AppSettings.SelectableMaxTokensOptions[0];
        foreach (var candidate in AppSettings.SelectableMaxTokensOptions)
        {
            if (candidate > value) break;
            option = candidate;
        }
        return option;
    }

    internal static int SnapDownToSelectableContextOption(int value)
    {
        var option = AppSettings.SelectableContextOptions[0];
        foreach (var candidate in AppSettings.SelectableContextOptions)
        {
            if (candidate > value) break;
            option = candidate;
        }
        return option;
    }

    private static int SnapToOption(int value, int[] options)
    {
        if (value <= options[0]) return options[0];
        if (value >= options[^1]) return options[^1];

        var best = options[0];
        var bestDistance = Math.Abs(value - best);
        for (var i = 1; i < options.Length; i++)
        {
            var distance = Math.Abs(value - options[i]);
            if (distance >= bestDistance) continue;
            best = options[i];
            bestDistance = distance;
        }

        return best;
    }

    /// <summary>
    /// Clamps/fixes out-of-range numeric settings in place and returns true iff
    /// any value changed, so load-time corrections are persisted by Save().
    /// </summary>
    internal static bool NormalizeNumericSettings(AppSettings settings)
    {
        var changed = false;

        var context = SnapToSelectableContextOption(settings.ContextSize);
        if (settings.ContextSize != context)
        {
            settings.ContextSize = context;
            changed = true;
        }

        if (!double.IsFinite(settings.Temperature) || settings.Temperature is < 0 or > 2)
        {
            settings.Temperature = 0.7;
            changed = true;
        }

        var maxTokens = SnapToSelectableMaxTokensOption(settings.MaxTokens);
        if (settings.MaxTokens != maxTokens)
        {
            settings.MaxTokens = maxTokens;
            changed = true;
        }

        if (!double.IsFinite(settings.BasaltResidentBudgetGb) || settings.BasaltResidentBudgetGb < 0)
        {
            settings.BasaltResidentBudgetGb = 0;
            changed = true;
        }
        else if (settings.BasaltResidentBudgetGb > 32)
        {
            settings.BasaltResidentBudgetGb = 32;
            changed = true;
        }

        if (settings.AgentTaskTimeLimitSeconds < 0)
        {
            settings.AgentTaskTimeLimitSeconds = 0;
            changed = true;
        }
        else if (settings.AgentTaskTimeLimitSeconds is > 0 and < 5)
        {
            settings.AgentTaskTimeLimitSeconds = 5;
            changed = true;
        }
        else if (settings.AgentTaskTimeLimitSeconds == 300)
        {
            // Previous default (0.1.x) -> new default 60s; a deliberately set 300 is
            // indistinguishable and migrates too (re-set it in Settings if wanted).
            settings.AgentTaskTimeLimitSeconds = 60;
            changed = true;
        }

        // Chat history retention: accept 20-500 messages; anything else (hand-edited
        // JSON) falls back to the 120 default rather than clamping, so a typo never
        // silently pins history at a boundary value.
        if (settings.ChatHistoryMessageLimit is < 20 or > 500)
        {
            settings.ChatHistoryMessageLimit = 120;
            changed = true;
        }

        return changed;
    }

    private static bool HasTopLevelBasaltModel(string? folder)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(folder) &&
                   Directory.Exists(folder) &&
                   Directory.EnumerateFiles(folder, "*.basalt").Any();
        }
        catch
        {
            return false;
        }
    }
}
