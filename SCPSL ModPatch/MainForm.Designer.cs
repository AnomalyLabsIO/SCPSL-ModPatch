namespace SCPSL_ModPatch
{
    partial class MainForm
    {
        /// <summary>
        ///  Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        ///  Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        ///  Required method for Designer support - do not modify
        ///  the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();
            System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(MainForm));
            il2cppButton = new Button();
            openSettingsButton = new Button();
            versionGroupBox = new GroupBox();
            versionComboBox = new ComboBox();
            updatePatchInfoButton = new Button();
            patchInfoToolTip = new ToolTip(components);
            patchButton = new Button();
            unpatchButton = new Button();
            installationStatus = new Label();
            detectedProfile = new Label();
            keepLauncher = new CheckBox();
            keepMetadata = new CheckBox();
            changeVersionButton = new Button();
            versionTextBox = new TextBox();
            versionChangerBox = new GroupBox();
            versionGroupBox.SuspendLayout();
            versionChangerBox.SuspendLayout();
            SuspendLayout();
            // 
            // il2cppButton
            // 
            il2cppButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            il2cppButton.Location = new Point(10, 347);
            il2cppButton.Margin = new Padding(3, 2, 3, 2);
            il2cppButton.Name = "il2cppButton";
            il2cppButton.Size = new Size(511, 40);
            il2cppButton.TabIndex = 5;
            il2cppButton.Text = "Load game";
            il2cppButton.UseVisualStyleBackColor = true;
            il2cppButton.Click += il2cppButton_Click;
            // 
            // openSettingsButton
            // 
            openSettingsButton.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            openSettingsButton.Location = new Point(10, 11);
            openSettingsButton.Margin = new Padding(3, 2, 3, 2);
            openSettingsButton.Name = "openSettingsButton";
            openSettingsButton.Size = new Size(511, 40);
            openSettingsButton.TabIndex = 0;
            openSettingsButton.Text = "Open settings";
            openSettingsButton.UseVisualStyleBackColor = true;
            openSettingsButton.Click += openSettingsButton_Click;
            // 
            // versionGroupBox
            // 
            versionGroupBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            versionGroupBox.Controls.Add(versionComboBox);
            versionGroupBox.Controls.Add(updatePatchInfoButton);
            versionGroupBox.Location = new Point(10, 55);
            versionGroupBox.Margin = new Padding(3, 2, 3, 2);
            versionGroupBox.Name = "versionGroupBox";
            versionGroupBox.Padding = new Padding(3, 2, 3, 2);
            versionGroupBox.Size = new Size(511, 47);
            versionGroupBox.TabIndex = 1;
            versionGroupBox.TabStop = false;
            versionGroupBox.Text = "Initial patch profile";
            // 
            // versionComboBox
            // 
            versionComboBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            versionComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            versionComboBox.FormattingEnabled = true;
            versionComboBox.Location = new Point(3, 18);
            versionComboBox.Name = "versionComboBox";
            versionComboBox.Size = new Size(471, 23);
            versionComboBox.TabIndex = 0;
            //
            // updatePatchInfoButton
            //
            updatePatchInfoButton.AccessibleName = "Download patch definitions";
            updatePatchInfoButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            updatePatchInfoButton.Font = new Font("Segoe MDL2 Assets", 10F, FontStyle.Regular, GraphicsUnit.Point);
            updatePatchInfoButton.Location = new Point(480, 17);
            updatePatchInfoButton.Name = "updatePatchInfoButton";
            updatePatchInfoButton.Size = new Size(28, 25);
            updatePatchInfoButton.TabIndex = 1;
            updatePatchInfoButton.Text = "\uE896";
            updatePatchInfoButton.UseVisualStyleBackColor = true;
            patchInfoToolTip.SetToolTip(updatePatchInfoButton, "Download patch info from GitHub");
            updatePatchInfoButton.Click += updatePatchInfoButton_Click;
            //
            // patchButton
            // 
            patchButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            patchButton.Location = new Point(10, 391);
            patchButton.Margin = new Padding(2);
            patchButton.Name = "patchButton";
            patchButton.Size = new Size(328, 40);
            patchButton.TabIndex = 6;
            patchButton.Text = "Patch game";
            patchButton.UseVisualStyleBackColor = true;
            patchButton.Click += patchButton_Click;
            //
            // unpatchButton
            //
            unpatchButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            unpatchButton.Location = new Point(344, 391);
            unpatchButton.Name = "unpatchButton";
            unpatchButton.Size = new Size(177, 40);
            unpatchButton.TabIndex = 7;
            unpatchButton.Text = "Unpatch game";
            unpatchButton.UseVisualStyleBackColor = true;
            unpatchButton.Click += unpatchButton_Click;
            //
            // installationStatus
            //
            installationStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            installationStatus.AutoEllipsis = true;
            installationStatus.Location = new Point(10, 275);
            installationStatus.Name = "installationStatus";
            installationStatus.Size = new Size(511, 39);
            installationStatus.TextAlign = ContentAlignment.MiddleCenter;
            installationStatus.UseMnemonic = false;
            //
            // detectedProfile
            //
            detectedProfile.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            detectedProfile.AutoEllipsis = true;
            detectedProfile.Location = new Point(5, 83);
            detectedProfile.Name = "detectedProfile";
            detectedProfile.Size = new Size(502, 23);
            detectedProfile.TextAlign = ContentAlignment.MiddleCenter;
            detectedProfile.UseMnemonic = false;
            //
            // keepLauncher
            //
            keepLauncher.AutoSize = true;
            keepLauncher.Location = new Point(15, 319);
            keepLauncher.Name = "keepLauncher";
            keepLauncher.TabIndex = 3;
            keepLauncher.Text = "Keep existing SCPSL.exe";
            keepLauncher.UseVisualStyleBackColor = true;
            //
            // keepMetadata
            //
            keepMetadata.AutoSize = true;
            keepMetadata.Location = new Point(236, 319);
            keepMetadata.Name = "keepMetadata";
            keepMetadata.TabIndex = 4;
            keepMetadata.Text = "Keep global-metadata.dat unchanged";
            keepMetadata.UseVisualStyleBackColor = true;
            // 
            // changeVersionButton
            // 
            changeVersionButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            changeVersionButton.Location = new Point(5, 112);
            changeVersionButton.Margin = new Padding(2);
            changeVersionButton.Name = "changeVersionButton";
            changeVersionButton.Size = new Size(502, 45);
            changeVersionButton.TabIndex = 0;
            changeVersionButton.Text = "Change version";
            changeVersionButton.UseVisualStyleBackColor = true;
            changeVersionButton.Click += changeVersionButton_Click;
            // 
            // versionTextBox
            // 
            versionTextBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            versionTextBox.BackColor = SystemColors.Control;
            versionTextBox.BorderStyle = BorderStyle.None;
            versionTextBox.Font = new Font("Segoe UI", 12F, FontStyle.Regular, GraphicsUnit.Point);
            versionTextBox.Location = new Point(5, 21);
            versionTextBox.Margin = new Padding(2);
            versionTextBox.Multiline = true;
            versionTextBox.Name = "versionTextBox";
            versionTextBox.ReadOnly = true;
            versionTextBox.Size = new Size(502, 62);
            versionTextBox.TabIndex = 7;
            versionTextBox.TabStop = false;
            versionTextBox.Text = "Game version:\r\nNot loaded";
            versionTextBox.TextAlign = HorizontalAlignment.Center;
            // 
            // versionChangerBox
            // 
            versionChangerBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            versionChangerBox.Controls.Add(versionTextBox);
            versionChangerBox.Controls.Add(detectedProfile);
            versionChangerBox.Controls.Add(changeVersionButton);
            versionChangerBox.Location = new Point(10, 106);
            versionChangerBox.Margin = new Padding(2);
            versionChangerBox.Name = "versionChangerBox";
            versionChangerBox.Padding = new Padding(2);
            versionChangerBox.Size = new Size(511, 162);
            versionChangerBox.TabIndex = 2;
            versionChangerBox.TabStop = false;
            versionChangerBox.Text = "Game details";
            // 
            // MainForm
            // 
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(530, 442);
            Controls.Add(versionChangerBox);
            Controls.Add(keepLauncher);
            Controls.Add(keepMetadata);
            Controls.Add(installationStatus);
            Controls.Add(unpatchButton);
            Controls.Add(patchButton);
            Controls.Add(versionGroupBox);
            Controls.Add(il2cppButton);
            Controls.Add(openSettingsButton);
            Icon = (Icon)resources.GetObject("$this.Icon");
            Margin = new Padding(3, 2, 3, 2);
            MinimumSize = new Size(546, 481);
            Name = "MainForm";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "SCPSL ModPatch";
            Shown += MainForm_Shown;
            versionGroupBox.ResumeLayout(false);
            versionChangerBox.ResumeLayout(false);
            versionChangerBox.PerformLayout();
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion
        private Button il2cppButton;
        private Button openSettingsButton;
        private GroupBox versionGroupBox;
        private Button patchButton;
        private Button unpatchButton;
        private Label installationStatus;
        private Label detectedProfile;
        private CheckBox keepLauncher;
        private CheckBox keepMetadata;
        private Button changeVersionButton;
        private TextBox versionTextBox;
        private GroupBox versionChangerBox;
        private ComboBox versionComboBox;
        private Button updatePatchInfoButton;
        private ToolTip patchInfoToolTip;
    }
}
