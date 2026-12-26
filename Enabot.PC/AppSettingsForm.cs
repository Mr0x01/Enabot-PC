namespace Enabot.PC;

internal sealed partial class AppSettingsForm : Form
{
    public AppSettings Settings { get; }

    public AppSettingsForm(AppSettings settings)
    {
        InitializeComponent();
        Settings = settings.Clone();
        inputApiBaseUrl.Text = settings.ApiBaseUrl;
        inputBodyEncryptKeyS2.Text = settings.BodyEncryptKeyS2;
        inputAccessKeySecretS2.Text = settings.AccessKeySecretS2;
        inputTutkLicense.Text = settings.TutkLicense;
        inputTutkAuthKey.Text = settings.TutkAuthKey;
        inputAvTimeoutSeconds.Value = settings.AvTimeoutSeconds;
        inputVideoTargetBufferMs.Value = settings.VideoTargetBufferMs;
        saveButton.Click += SaveSettings;
    }

    private void SaveSettings(object? sender, EventArgs e)
    {
        Settings.ApiBaseUrl = inputApiBaseUrl.Text.Trim();
        Settings.BodyEncryptKeyS2 = inputBodyEncryptKeyS2.Text.Trim();
        Settings.AccessKeySecretS2 = inputAccessKeySecretS2.Text.Trim();
        Settings.TutkLicense = inputTutkLicense.Text.Trim();
        Settings.TutkAuthKey = inputTutkAuthKey.Text.Trim();
        Settings.AvTimeoutSeconds = (int)inputAvTimeoutSeconds.Value;
        Settings.VideoTargetBufferMs = (int)inputVideoTargetBufferMs.Value;
        if (!Uri.TryCreate(Settings.ApiBaseUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            MessageBox.Show(this, "Enter a valid HTTPS API URL.", Text);
            return;
        }
        if (System.Text.Encoding.UTF8.GetByteCount(Settings.BodyEncryptKeyS2) is not (16 or 24 or 32))
        {
            MessageBox.Show(this, "bodyEncryptKeyS2 must be 16, 24 or 32 bytes in UTF-8.", Text);
            inputBodyEncryptKeyS2.Focus();
            return;
        }
        if (Settings.AccessKeySecretS2.Length == 0 || Settings.TutkLicense.Length == 0)
        {
            MessageBox.Show(this, "Enter accessKeySecretS2 and license_key.", Text);
            (Settings.AccessKeySecretS2.Length == 0 ? inputAccessKeySecretS2 : inputTutkLicense).Focus();
            return;
        }
        if (!AppSettings.IsValidAuthKey(Settings.TutkAuthKey))
        {
            MessageBox.Show(this, "iotc_auth_key must contain 8 ASCII letters or digits.", Text);
            inputTutkAuthKey.Focus();
            inputTutkAuthKey.SelectAll();
            return;
        }
        Settings.Normalize();
        DialogResult = DialogResult.OK;
    }
}
