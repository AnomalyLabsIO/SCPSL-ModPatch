using SCPSL_ModPatch.CommandLine;
using SCPSL_ModPatch.IL2Cpp;
using SCPSL_ModPatch.PatchUtils;

namespace SCPSL_ModPatch
{
    public partial class MainForm : Form
    {
        static readonly string BundledPatchInfo = Path.Combine(AppContext.BaseDirectory, "patchinfo.json");
        static readonly HttpClient LauncherClient = new();

        Configuration _config;
        PatchInfo _patchInfo;
        string GamePath => _config.GameFolder_Path;
        string GameAssemblyPath => Path.Combine(GamePath, "GameAssembly.dll");
        string PatchInfoPath => _config.CustomPatchInfoEnable ? _config.CustomPatchInfoPath : BundledPatchInfo;

        PatchSession? _patchSession;
        GameVersion? _gameVersion;
        GameInstallation? _installation;
        bool _busy;

        bool CanEdit => _installation is { Managed: false, Status: "original" or "version-edited" or "reverted" };

        public MainForm()
        {
            InitializeComponent();
            _config = SettingsForm.GetConfiguration();
            _patchInfo = !_config.CustomPatchInfoEnable && _config.AutoUpdatePatchInfo && !File.Exists(BundledPatchInfo)
                ? new PatchInfo() : GetPatchInfo(PatchInfoPath);
            UpdateVersionComboBox();
            versionComboBox.SelectedIndexChanged += (_, _) =>
            {
                ClearLoadedGame();
                UpdateControls();
            };
            patchInfoToolTip.SetToolTip(keepLauncher, "Skip the clean launcher when you already have a compatible SCPSL.exe.");
            patchInfoToolTip.SetToolTip(keepMetadata, "Use a private metadata copy when loading. Patching and version edits leave the file unchanged.");
            InspectInstallation();
            UpdateControls();
        }

        private async void MainForm_Shown(object? sender, EventArgs e)
        {
            if (!_config.CustomPatchInfoEnable && _config.AutoUpdatePatchInfo && !File.Exists(BundledPatchInfo))
                await UpdatePatchInfoAsync();
        }

        private PatchInfo GetPatchInfo(string patchInfoPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(patchInfoPath))
                    throw new InvalidDataException("Choose a patchinfo.json file in Open settings or disable custom patch definitions.");
                PatchInfo patchInfo = PatchInfo.Parse(File.ReadAllBytes(patchInfoPath));
                PatchTargetResolver.Validate(patchInfo);
                return patchInfo;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not load patch definitions from\r\n{patchInfoPath}\r\n\r\n{ex.Message}\r\n\r\n" +
                    "Restore the bundled patchinfo.json or download it again. For a custom file, check its path and contents in Open settings.",
                    "Patch definitions could not be loaded", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return new PatchInfo();
            }
        }

        private void UpdateVersionComboBox()
        {
            versionComboBox.Items.Clear();
            versionComboBox.Items.Add("Auto");
            versionComboBox.Items.AddRange(_patchInfo.versionRanges);
            versionComboBox.SelectedIndex = 0;
        }

        private void ClearLoadedGame()
        {
            _patchSession = null;
            _gameVersion = null;
        }

        private void InspectInstallation()
        {
            _installation = null;
            if (!Directory.Exists(GamePath))
            {
                installationStatus.Text = "Choose your game folder in Open settings.";
                return;
            }
            try
            {
                _installation = GameInstallation.Inspect(GamePath);
                installationStatus.Text = _installation switch
                {
                    { Managed: true } => "ModLaunch manages this installation. Use ModLaunch to update or restore it.",
                    { Status: "recovery-required" } => "An operation was interrupted. Use Unpatch game to restore saved files.",
                    { Status: "changed" } => "Game files changed after the last save. Restore matching files and press Load game to check again.",
                    { Status: "patched" } => "Patched",
                    { Status: "version-edited" } => "Version edited. Game patches have not been applied.",
                    { Status: "reverted" } => "Version edits reverted. A ModPatch record remains.",
                    _ => "No ModPatch record"
                };
                if (!_installation.Managed && _installation.CanUnpatch)
                    installationStatus.Text += _installation.DllOnly
                        ? "\r\nThe original launcher and metadata may be unavailable."
                        : "\r\nA backup is available.";
            }
            catch (Exception ex)
            {
                installationStatus.Text = $"Could not inspect the game. {ex.Message}";
            }
        }

        private void UpdateControls()
        {
            il2cppButton.Enabled = !_busy && _patchInfo.versionRanges.Length > 0;
            versionComboBox.Enabled = !_busy;
            openSettingsButton.Enabled = !_busy;
            updatePatchInfoButton.Enabled = !_busy && !_config.CustomPatchInfoEnable;
            keepLauncher.Enabled = keepMetadata.Enabled = !_busy && CanEdit;
            patchButton.Enabled = !_busy && CanEdit && _patchSession != null;
            changeVersionButton.Enabled = patchButton.Enabled && _gameVersion?.type.HasValue == true &&
                _patchSession?.Target.methods.gameVersionMethod != null;
            unpatchButton.Enabled = !_busy && _installation is { Managed: false, CanUnpatch: true };
            patchInfoToolTip.SetToolTip(updatePatchInfoButton, _config.CustomPatchInfoEnable
                ? "Disable custom patch definitions in settings to download from GitHub."
                : "Download the latest patch definitions from GitHub. This does not update the program.");
            patchInfoToolTip.SetToolTip(openSettingsButton, string.IsNullOrWhiteSpace(GamePath)
                ? "Choose the folder containing SCPSL.exe and SCPSL_Data."
                : GamePath);

            string? buildType = _gameVersion?.type?.ToString() ?? _installation?.GameBuildType;
            string? version = _gameVersion?.ToString() ?? _installation?.GameVersion;
            versionTextBox.Text = (buildType == null ? "Game version" : $"Game version ({buildType})") +
                "\r\n" + (version ?? "Not loaded");
            string? profile = _patchSession?.Target.ToString() ?? _installation?.Profile;
            int? schema = _patchSession?.Target.metadataVersion ?? _installation?.MetadataVersion;
            string metadata = _patchSession is { MetadataNormalizedForParser: true } session
                ? $"Loaded v{session.OriginalMetadataVersion}  ·  Parser v{schema}" : $"Metadata v{schema}";
            detectedProfile.Text = profile == null ? string.Empty : $"Detected profile  {profile}  ·  {metadata}";
        }

        private async void updatePatchInfoButton_Click(object sender, EventArgs e)
        {
            await UpdatePatchInfoAsync();
        }

        private async Task UpdatePatchInfoAsync()
        {
            if (_busy || _config.CustomPatchInfoEnable)
                return;

            _busy = true;
            UpdateControls();
            try
            {
                _patchInfo = await Updater.UpdatePatchInfoAsync(BundledPatchInfo);
                ClearLoadedGame();
                UpdateVersionComboBox();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Patch info update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _busy = false;
                UpdateControls();
            }
        }

        private void openSettingsButton_Click(object sender, EventArgs e)
        {
            using SettingsForm settingsForm = new SettingsForm();
            settingsForm.ShowDialog(this);
            string previousGamePath = GamePath;
            string previousPatchInfo = PatchInfoPath;
            _config = SettingsForm.GetConfiguration();
            if (!string.Equals(previousGamePath, GamePath, StringComparison.OrdinalIgnoreCase))
            {
                ClearLoadedGame();
                versionComboBox.SelectedIndex = 0;
                keepLauncher.Checked = keepMetadata.Checked = false;
            }
            if (!string.Equals(previousPatchInfo, PatchInfoPath, StringComparison.OrdinalIgnoreCase) || _patchInfo.versionRanges.Length == 0)
            {
                ClearLoadedGame();
                _patchInfo = GetPatchInfo(PatchInfoPath);
                UpdateVersionComboBox();
            }
            InspectInstallation();
            UpdateControls();
        }

        private async void il2cppButton_Click(object sender, EventArgs e)
        {
            ClearLoadedGame();
            InspectInstallation();
            if (!CanEdit)
            {
                UpdateControls();
                MessageBox.Show(this, installationStatus.Text, "Game status", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _busy = true;
            UpdateControls();
            il2cppButton.Text = "Loading game...";
            try
            {
                // Only a user-selected profile overrides automatic parser selection.
                _patchSession = await PatchSession.LoadAsync(GamePath, _patchInfo, versionComboBox.SelectedItem as VersionRangeInfo);
                _gameVersion = _patchSession.DetectedVersion;
            }
            catch (FileIsProtectedException)
            {
                try
                {
                    Unpacker unpacker = new Unpacker(_config.Unlicense_Path, GameAssemblyPath);
                    await unpacker.UnpackGameAssemblyAsync(this);
                    InspectInstallation();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Game unpacking failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Game load failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                il2cppButton.Text = "Load game";
                _busy = false;
                UpdateControls();
            }
        }

        private async void patchButton_Click(object sender, EventArgs e)
        {
            await SaveChangesAsync(null);
        }

        private async void changeVersionButton_Click(object sender, EventArgs e)
        {
            if (_patchSession == null || _gameVersion?.type == null)
                return;
            try
            {
                using var editor = new ChangeVersionForm(_gameVersion.Value,
                    _patchSession.Target.methods.gameVersionMethod?.hasDemoBuildTypes == true);
                editor.ShowDialog(this);
                GameVersion requested = editor.version;
                if (editor.versionChanged && !requested.Equals(_gameVersion.Value))
                    await SaveChangesAsync(requested);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Version change failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private byte[]? PrepareLauncher(PatchSession session)
        {
            var profile = session.Target;
            if (string.IsNullOrWhiteSpace(profile.cleanLauncherPath))
                throw new InvalidDataException("The selected profile has no clean launcher path.");
            string path = Path.GetFullPath(profile.cleanLauncherPath, Path.GetDirectoryName(Path.GetFullPath(PatchInfoPath))!);
            CheckInputs(session, path);
            if (!File.Exists(path))
            {
                string? url = profile.cleanLauncherUrl;
                if (string.IsNullOrWhiteSpace(url))
                    throw new FileNotFoundException($"The selected profile needs a clean launcher at\r\n{path}");
                if (MessageBox.Show(this, $"The matching clean launcher is missing. Download it from\r\n{url}\r\n\r\n" +
                    "Declining leaves the game unchanged.", "Clean launcher required", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return null;

                byte[] data = Array.Empty<byte>();
                using var download = new DownloadForm(url, path, async (_, token) =>
                {
                    data = await LauncherClient.GetByteArrayAsync(url, token);
                    if (data.Length == 0) throw new InvalidDataException("The downloaded launcher is empty.");
                }, launcher: true);
                if (download.ShowDialog(this) != DialogResult.OK)
                    return null;

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, path);
                }
                finally { File.Delete(temp); }
            }
            CheckInputs(session, path);
            byte[] launcher = File.ReadAllBytes(path);
            if (launcher.Length == 0) throw new InvalidDataException("The clean launcher is empty.");
            return launcher;
        }

        private void CheckInputs(PatchSession session, string? launcher = null)
        {
            string[] paths = { GameAssemblyPath, session.MetadataPath, Path.Combine(GamePath, "SCPSL.exe"),
                Path.Combine(GamePath, "UnityPlayer.dll"), Path.Combine(GamePath, UnityBundleVersionCorrection.RelativePath), PatchInfoPath };
            HeadlessCommand.EnsureDistinctNativeFiles(launcher == null ? paths : paths.Append(launcher).ToArray());
        }

        private async Task SaveChangesAsync(GameVersion? edit)
        {
            if (_busy || !CanEdit || _patchSession is not { } session)
                return;
            _busy = true;
            UpdateControls();
            try
            {
                byte[]? launcher = null;
                if (edit == null && !keepLauncher.Checked)
                {
                    launcher = PrepareLauncher(session);
                    if (launcher == null) return;
                }
                else CheckInputs(session);

                var patcher = new Patcher(GameAssemblyPath, session.AssemblyData, session.Manager, session.Target);
                if (edit is GameVersion version) patcher.ChangeGameVersion(version);
                else patcher.PatchGameAssembly();

                installationStatus.Text = "Saving changes...";
                bool writeMetadata = !keepMetadata.Checked;
                await Task.Run(() => session.Commit(patcher, launcher, writeMetadata));
                if (edit.HasValue)
                    _gameVersion = edit;
                else
                {
                    ClearLoadedGame();
                    string result = patcher.PatchOutcomes.Any(item => item.Status == "applied")
                        ? "GameAssembly.dll was patched." : "No native patches applied for this profile.";
                    string launcherMessage = launcher == null ? "SCPSL.exe was left unchanged." : "The clean launcher was installed.";
                    MessageBox.Show(this, $"{result} {launcherMessage}", "Patch complete",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                ClearLoadedGame();
                MessageBox.Show(this, ex.Message, edit.HasValue ? "Version change failed" : "Patch failed",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                InspectInstallation();
                _busy = false;
                UpdateControls();
            }
        }

        private async void unpatchButton_Click(object sender, EventArgs e)
        {
            InspectInstallation();
            UpdateControls();
            if (!unpatchButton.Enabled || _installation == null) return;
            string action = _installation.DllOnly
                ? "Restore GameAssembly.dll and any other backed-up files? The original launcher and metadata may be unavailable."
                : "Restore the backed-up game files? This undoes the saved patches and version edits.";
            if (MessageBox.Show(this, $"{action}\r\n\r\n{GamePath}", "Unpatch game", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            _busy = true;
            ClearLoadedGame();
            UpdateControls();
            installationStatus.Text = "Restoring game files...";
            try
            {
                await Task.Run(() => GameInstallation.Unpatch(GamePath));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Restore failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                InspectInstallation();
                _busy = false;
                UpdateControls();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
            base.OnFormClosing(e);
        }
    }
}
