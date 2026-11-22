namespace SCPSL_ModPatch
{
    public partial class ChangeVersionForm : Form
    {
        public GameVersion version;
        public bool versionChanged = false;

        public ChangeVersionForm(GameVersion version, bool hasDemoBuildTypes = false)
        {
            InitializeComponent();
            versionTypeBox.Items.AddRange(Enum.GetValues<GameVersion.VersionType>()
                .Where(type => hasDemoBuildTypes || type is not (GameVersion.VersionType.PrivateBetaDemo or GameVersion.VersionType.PrivateBetaDemoRC))
                .Cast<object>().ToArray());
            this.version = version;
            versionTextBox.Text = version.ToString();
            if (!version.type.HasValue || !versionTypeBox.Items.Contains(version.type.Value))
            {
                throw new ArgumentException("Invalid version type. Probably game version was not loaded properly.");
            }
            versionTypeBox.SelectedItem = version.type.Value;
        }

        private void changeButton_Click(object sender, EventArgs e)
        {
            try
            {
                version = new GameVersion(versionTextBox.Text, version.type!.Value);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            versionChanged = true;
            Close();
        }

        private void versionTypeBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (versionTypeBox.SelectedItem is GameVersion.VersionType selected)
                version.type = selected;
        }
    }
}
