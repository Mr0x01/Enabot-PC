namespace Enabot.PC;

partial class AppSettingsForm
{
    private Label labelApiBaseUrl = null!;
    private TextBox inputApiBaseUrl = null!;
    private Label labelBodyEncryptKeyS2 = null!;
    private TextBox inputBodyEncryptKeyS2 = null!;
    private Label labelAccessKeySecretS2 = null!;
    private TextBox inputAccessKeySecretS2 = null!;
    private Label labelTutkLicense = null!;
    private TextBox inputTutkLicense = null!;
    private Label labelTutkAuthKey = null!;
    private TextBox inputTutkAuthKey = null!;
    private Label labelAvTimeoutSeconds = null!;
    private NumericUpDown inputAvTimeoutSeconds = null!;
    private Label labelVideoTargetBufferMs = null!;
    private NumericUpDown inputVideoTargetBufferMs = null!;
    private Button saveButton = null!;
    private Button cancelButton = null!;

    private void InitializeComponent()
    {
        labelApiBaseUrl = new Label();
        inputApiBaseUrl = new TextBox();
        labelBodyEncryptKeyS2 = new Label();
        inputBodyEncryptKeyS2 = new TextBox();
        labelAccessKeySecretS2 = new Label();
        inputAccessKeySecretS2 = new TextBox();
        labelTutkLicense = new Label();
        inputTutkLicense = new TextBox();
        labelTutkAuthKey = new Label();
        inputTutkAuthKey = new TextBox();
        labelAvTimeoutSeconds = new Label();
        inputAvTimeoutSeconds = new NumericUpDown();
        labelVideoTargetBufferMs = new Label();
        inputVideoTargetBufferMs = new NumericUpDown();
        saveButton = new Button();
        cancelButton = new Button();
        ((System.ComponentModel.ISupportInitialize)inputAvTimeoutSeconds).BeginInit();
        ((System.ComponentModel.ISupportInitialize)inputVideoTargetBufferMs).BeginInit();
        SuspendLayout();
        // 
        // labelApiBaseUrl
        // 
        labelApiBaseUrl.AutoSize = true;
        labelApiBaseUrl.Location = new Point(18, 28);
        labelApiBaseUrl.Name = "labelApiBaseUrl";
        labelApiBaseUrl.Size = new Size(54, 17);
        labelApiBaseUrl.TabIndex = 0;
        labelApiBaseUrl.Text = "API URL";
        // 
        // inputApiBaseUrl
        // 
        inputApiBaseUrl.Location = new Point(243, 24);
        inputApiBaseUrl.Name = "inputApiBaseUrl";
        inputApiBaseUrl.Size = new Size(370, 23);
        inputApiBaseUrl.TabIndex = 0;
        // 
        // labelBodyEncryptKeyS2
        // 
        labelBodyEncryptKeyS2.AutoSize = true;
        labelBodyEncryptKeyS2.Location = new Point(18, 70);
        labelBodyEncryptKeyS2.Name = "labelBodyEncryptKeyS2";
        labelBodyEncryptKeyS2.Size = new Size(116, 17);
        labelBodyEncryptKeyS2.TabIndex = 1;
        labelBodyEncryptKeyS2.Text = "bodyEncryptKeyS2";
        // 
        // inputBodyEncryptKeyS2
        // 
        inputBodyEncryptKeyS2.Location = new Point(243, 66);
        inputBodyEncryptKeyS2.Name = "inputBodyEncryptKeyS2";
        inputBodyEncryptKeyS2.Size = new Size(370, 23);
        inputBodyEncryptKeyS2.TabIndex = 1;
        inputBodyEncryptKeyS2.UseSystemPasswordChar = true;
        // 
        // labelAccessKeySecretS2
        // 
        labelAccessKeySecretS2.AutoSize = true;
        labelAccessKeySecretS2.Location = new Point(18, 112);
        labelAccessKeySecretS2.Name = "labelAccessKeySecretS2";
        labelAccessKeySecretS2.Size = new Size(117, 17);
        labelAccessKeySecretS2.TabIndex = 2;
        labelAccessKeySecretS2.Text = "accessKeySecretS2";
        // 
        // inputAccessKeySecretS2
        // 
        inputAccessKeySecretS2.Location = new Point(243, 108);
        inputAccessKeySecretS2.Name = "inputAccessKeySecretS2";
        inputAccessKeySecretS2.Size = new Size(370, 23);
        inputAccessKeySecretS2.TabIndex = 2;
        inputAccessKeySecretS2.UseSystemPasswordChar = true;
        // 
        // labelTutkLicense
        // 
        labelTutkLicense.AutoSize = true;
        labelTutkLicense.Location = new Point(18, 154);
        labelTutkLicense.Name = "labelTutkLicense";
        labelTutkLicense.Size = new Size(72, 17);
        labelTutkLicense.TabIndex = 3;
        labelTutkLicense.Text = "license_key";
        // 
        // inputTutkLicense
        // 
        inputTutkLicense.Location = new Point(243, 150);
        inputTutkLicense.Name = "inputTutkLicense";
        inputTutkLicense.Size = new Size(370, 23);
        inputTutkLicense.TabIndex = 3;
        inputTutkLicense.UseSystemPasswordChar = true;
        // 
        // labelTutkAuthKey
        // 
        labelTutkAuthKey.AutoSize = true;
        labelTutkAuthKey.Location = new Point(18, 196);
        labelTutkAuthKey.Name = "labelTutkAuthKey";
        labelTutkAuthKey.Size = new Size(84, 17);
        labelTutkAuthKey.TabIndex = 4;
        labelTutkAuthKey.Text = "iotc_auth_key";
        // 
        // inputTutkAuthKey
        // 
        inputTutkAuthKey.Location = new Point(243, 192);
        inputTutkAuthKey.Name = "inputTutkAuthKey";
        inputTutkAuthKey.Size = new Size(370, 23);
        inputTutkAuthKey.TabIndex = 4;
        inputTutkAuthKey.UseSystemPasswordChar = true;
        // 
        // labelAvTimeoutSeconds
        // 
        labelAvTimeoutSeconds.AutoSize = true;
        labelAvTimeoutSeconds.Location = new Point(18, 238);
        labelAvTimeoutSeconds.Name = "labelAvTimeoutSeconds";
        labelAvTimeoutSeconds.Size = new Size(181, 17);
        labelAvTimeoutSeconds.TabIndex = 5;
        labelAvTimeoutSeconds.Text = "Connection timeout (seconds)";
        // 
        // inputAvTimeoutSeconds
        // 
        inputAvTimeoutSeconds.Location = new Point(243, 233);
        inputAvTimeoutSeconds.Maximum = new decimal(new int[] { 120, 0, 0, 0 });
        inputAvTimeoutSeconds.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        inputAvTimeoutSeconds.Name = "inputAvTimeoutSeconds";
        inputAvTimeoutSeconds.Size = new Size(100, 23);
        inputAvTimeoutSeconds.TabIndex = 5;
        inputAvTimeoutSeconds.Value = new decimal(new int[] { 1, 0, 0, 0 });
        // 
        // labelVideoTargetBufferMs
        // 
        labelVideoTargetBufferMs.AutoSize = true;
        labelVideoTargetBufferMs.Location = new Point(18, 280);
        labelVideoTargetBufferMs.Name = "labelVideoTargetBufferMs";
        labelVideoTargetBufferMs.Size = new Size(110, 17);
        labelVideoTargetBufferMs.TabIndex = 6;
        labelVideoTargetBufferMs.Text = "Video buffer (ms)";
        // 
        // inputVideoTargetBufferMs
        // 
        inputVideoTargetBufferMs.Location = new Point(243, 275);
        inputVideoTargetBufferMs.Maximum = new decimal(new int[] { 150, 0, 0, 0 });
        inputVideoTargetBufferMs.Minimum = new decimal(new int[] { 100, 0, 0, 0 });
        inputVideoTargetBufferMs.Name = "inputVideoTargetBufferMs";
        inputVideoTargetBufferMs.Size = new Size(100, 23);
        inputVideoTargetBufferMs.TabIndex = 6;
        inputVideoTargetBufferMs.Value = new decimal(new int[] { 100, 0, 0, 0 });
        // 
        // saveButton
        // 
        saveButton.Location = new Point(405, 331);
        saveButton.Name = "saveButton";
        saveButton.Size = new Size(100, 36);
        saveButton.TabIndex = 7;
        saveButton.Text = "Save";
        // 
        // cancelButton
        // 
        cancelButton.DialogResult = DialogResult.Cancel;
        cancelButton.Location = new Point(513, 331);
        cancelButton.Name = "cancelButton";
        cancelButton.Size = new Size(100, 36);
        cancelButton.TabIndex = 8;
        cancelButton.Text = "Cancel";
        // 
        // AppSettingsForm
        // 
        AcceptButton = saveButton;
        AutoScaleDimensions = new SizeF(7F, 17F);
        AutoScaleMode = AutoScaleMode.Font;
        CancelButton = cancelButton;
        ClientSize = new Size(635, 388);
        Controls.Add(labelApiBaseUrl);
        Controls.Add(inputApiBaseUrl);
        Controls.Add(labelBodyEncryptKeyS2);
        Controls.Add(inputBodyEncryptKeyS2);
        Controls.Add(labelAccessKeySecretS2);
        Controls.Add(inputAccessKeySecretS2);
        Controls.Add(labelTutkLicense);
        Controls.Add(inputTutkLicense);
        Controls.Add(labelTutkAuthKey);
        Controls.Add(inputTutkAuthKey);
        Controls.Add(labelAvTimeoutSeconds);
        Controls.Add(inputAvTimeoutSeconds);
        Controls.Add(labelVideoTargetBufferMs);
        Controls.Add(inputVideoTargetBufferMs);
        Controls.Add(saveButton);
        Controls.Add(cancelButton);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Name = "AppSettingsForm";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = "Settings";
        ((System.ComponentModel.ISupportInitialize)inputAvTimeoutSeconds).EndInit();
        ((System.ComponentModel.ISupportInitialize)inputVideoTargetBufferMs).EndInit();
        ResumeLayout(false);
        PerformLayout();
    }
}
