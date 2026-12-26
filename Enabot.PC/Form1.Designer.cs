namespace Enabot.PC;

partial class Form1
{
    private System.ComponentModel.IContainer components = null!;
    private Panel topPanel = null!;
    private Label lblAccount = null!;
    private Label lblPassword = null!;
    private Label lblRegion = null!;
    private Label lblRobotId = null!;
    private Label lblStatus = null!;
    private Label lblConnectionDiagnostics = null!;
    private TextBox txtAccount = null!;
    private TextBox txtPassword = null!;
    private ComboBox cmbRegion = null!;
    private ComboBox cmbRobots = null!;
    private Button btnLogin = null!;
    private Button btnSettings = null!;
    private Button btnConnect = null!;
    private Button btnRobotAlbum = null!;
    private Button btnSnapshot = null!;
    private Button btnRecord = null!;
    private CheckBox chkKeyboardControl = null!;
    private Button btnMotionStop = null!;
    private Button btnActionReturn = null!;
    private CheckBox chkListen = null!;
    private CheckBox chkTalk = null!;
    private VirtualJoystick _virtualJoystick = null!;
    private Panel videoHost = null!;
    private NativeVideoView videoView = null!;
    private TextBox txtLog = null!;

    protected override void Dispose(bool disposing)
    {
        if (disposing && components != null)
            components.Dispose();
        base.Dispose(disposing);
    }

    private void InitializeComponent()
    {
        topPanel = new Panel();
        lblAccount = new Label();
        txtAccount = new TextBox();
        lblPassword = new Label();
        txtPassword = new TextBox();
        lblRegion = new Label();
        cmbRegion = new ComboBox();
        btnLogin = new Button();
        btnSettings = new Button();
        lblRobotId = new Label();
        cmbRobots = new ComboBox();
        btnConnect = new Button();
        btnRobotAlbum = new Button();
        btnSnapshot = new Button();
        btnRecord = new Button();
        chkListen = new CheckBox();
        chkTalk = new CheckBox();
        chkKeyboardControl = new CheckBox();
        btnMotionStop = new Button();
        btnActionReturn = new Button();
        lblStatus = new Label();
        lblConnectionDiagnostics = new Label();
        _virtualJoystick = new VirtualJoystick();
        videoHost = new Panel();
        videoView = new NativeVideoView();
        txtLog = new TextBox();
        topPanel.SuspendLayout();
        videoHost.SuspendLayout();
        SuspendLayout();
        // 
        // topPanel
        // 
        topPanel.BackColor = Color.FromArgb(245, 247, 250);
        topPanel.Controls.Add(lblAccount);
        topPanel.Controls.Add(txtAccount);
        topPanel.Controls.Add(lblPassword);
        topPanel.Controls.Add(txtPassword);
        topPanel.Controls.Add(lblRegion);
        topPanel.Controls.Add(cmbRegion);
        topPanel.Controls.Add(btnLogin);
        topPanel.Controls.Add(btnSettings);
        topPanel.Controls.Add(lblRobotId);
        topPanel.Controls.Add(cmbRobots);
        topPanel.Controls.Add(btnConnect);
        topPanel.Controls.Add(btnRobotAlbum);
        topPanel.Controls.Add(btnSnapshot);
        topPanel.Controls.Add(btnRecord);
        topPanel.Controls.Add(chkListen);
        topPanel.Controls.Add(chkTalk);
        topPanel.Controls.Add(chkKeyboardControl);
        topPanel.Controls.Add(btnMotionStop);
        topPanel.Controls.Add(btnActionReturn);
        topPanel.Controls.Add(lblStatus);
        topPanel.Controls.Add(lblConnectionDiagnostics);
        topPanel.Dock = DockStyle.Top;
        topPanel.Location = new Point(0, 0);
        topPanel.Name = "topPanel";
        topPanel.Padding = new Padding(12, 14, 12, 14);
        topPanel.Size = new Size(1100, 188);
        topPanel.TabIndex = 0;
        // 
        // lblAccount
        // 
        lblAccount.AutoSize = true;
        lblAccount.Location = new Point(14, 18);
        lblAccount.Name = "lblAccount";
        lblAccount.Size = new Size(32, 17);
        lblAccount.TabIndex = 0;
        lblAccount.Text = "Account";
        // 
        // txtAccount
        // 
        txtAccount.Location = new Point(80, 14);
        txtAccount.Name = "txtAccount";
        txtAccount.Size = new Size(166, 23);
        txtAccount.TabIndex = 0;
        // 
        // lblPassword
        // 
        lblPassword.AutoSize = true;
        lblPassword.Location = new Point(263, 18);
        lblPassword.Name = "lblPassword";
        lblPassword.Size = new Size(32, 17);
        lblPassword.TabIndex = 1;
        lblPassword.Text = "Password";
        // 
        // txtPassword
        // 
        txtPassword.Location = new Point(339, 14);
        txtPassword.Name = "txtPassword";
        txtPassword.Size = new Size(166, 23);
        txtPassword.TabIndex = 1;
        txtPassword.UseSystemPasswordChar = true;
        // 
        // lblRegion
        // 
        lblRegion.AutoSize = true;
        lblRegion.Location = new Point(512, 18);
        lblRegion.Name = "lblRegion";
        lblRegion.Size = new Size(32, 17);
        lblRegion.TabIndex = 2;
        lblRegion.Text = "Region";
        // 
        // cmbRegion
        // 
        cmbRegion.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbRegion.DropDownWidth = 390;
        cmbRegion.AutoCompleteSource = AutoCompleteSource.ListItems;
        cmbRegion.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
        cmbRegion.Location = new Point(575, 14);
        cmbRegion.Name = "cmbRegion";
        cmbRegion.Size = new Size(268, 25);
        cmbRegion.TabIndex = 2;
        // 
        // btnLogin
        // 
        btnLogin.Location = new Point(858, 11);
        btnLogin.Name = "btnLogin";
        btnLogin.Size = new Size(92, 32);
        btnLogin.TabIndex = 3;
        btnLogin.Text = "Sign in";
        btnLogin.UseVisualStyleBackColor = true;
        // 
        // btnSettings
        // 
        btnSettings.Location = new Point(960, 11);
        btnSettings.Name = "btnSettings";
        btnSettings.Size = new Size(92, 32);
        btnSettings.TabIndex = 4;
        btnSettings.Text = "Settings";
        btnSettings.UseVisualStyleBackColor = true;
        // 
        // lblRobotId
        // 
        lblRobotId.AutoSize = true;
        lblRobotId.Location = new Point(14, 68);
        lblRobotId.Name = "lblRobotId";
        lblRobotId.Size = new Size(44, 17);
        lblRobotId.TabIndex = 5;
        lblRobotId.Text = "Robot";
        // 
        // cmbRobots
        // 
        cmbRobots.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbRobots.FormattingEnabled = true;
        cmbRobots.Location = new Point(80, 62);
        cmbRobots.Name = "cmbRobots";
        cmbRobots.Size = new Size(168, 25);
        cmbRobots.TabIndex = 5;
        cmbRobots.Visible = false;
        // 
        // btnConnect
        // 
        btnConnect.Enabled = false;
        btnConnect.Location = new Point(263, 60);
        btnConnect.Name = "btnConnect";
        btnConnect.Size = new Size(112, 32);
        btnConnect.TabIndex = 6;
        btnConnect.Text = "Live video";
        btnConnect.UseVisualStyleBackColor = true;
        // 
        // btnRobotAlbum
        // 
        btnRobotAlbum.Enabled = false;
        btnRobotAlbum.Location = new Point(14, 113);
        btnRobotAlbum.Name = "btnRobotAlbum";
        btnRobotAlbum.Size = new Size(112, 28);
        btnRobotAlbum.TabIndex = 8;
        btnRobotAlbum.Text = "Robot album";
        btnRobotAlbum.UseVisualStyleBackColor = true;
        // 
        // btnSnapshot
        // 
        btnSnapshot.Enabled = false;
        btnSnapshot.Location = new Point(134, 113);
        btnSnapshot.Name = "btnSnapshot";
        btnSnapshot.Size = new Size(92, 28);
        btnSnapshot.TabIndex = 9;
        btnSnapshot.Text = "Snapshot";
        btnSnapshot.UseVisualStyleBackColor = true;
        // 
        // btnRecord
        // 
        btnRecord.Enabled = false;
        btnRecord.Location = new Point(234, 113);
        btnRecord.Name = "btnRecord";
        btnRecord.Size = new Size(92, 28);
        btnRecord.TabIndex = 10;
        btnRecord.Text = "Record";
        btnRecord.UseVisualStyleBackColor = true;
        // 
        // chkListen
        // 
        chkListen.Checked = true;
        chkListen.CheckState = CheckState.Checked;
        chkListen.Enabled = false;
        chkListen.Location = new Point(342, 114);
        chkListen.Name = "chkListen";
        chkListen.Size = new Size(78, 26);
        chkListen.TabIndex = 11;
        chkListen.Text = "Listen";
        // 
        // chkTalk
        // 
        chkTalk.Enabled = false;
        chkTalk.Location = new Point(428, 114);
        chkTalk.Name = "chkTalk";
        chkTalk.Size = new Size(78, 26);
        chkTalk.TabIndex = 12;
        chkTalk.Text = "Talk";
        // 
        // chkKeyboardControl
        // 
        chkKeyboardControl.AutoSize = true;
        chkKeyboardControl.Checked = true;
        chkKeyboardControl.CheckState = CheckState.Checked;
        chkKeyboardControl.Enabled = false;
        chkKeyboardControl.Location = new Point(14, 153);
        chkKeyboardControl.Name = "chkKeyboardControl";
        chkKeyboardControl.Size = new Size(123, 21);
        chkKeyboardControl.TabIndex = 15;
        chkKeyboardControl.Text = "Keyboard / Joystick";
        chkKeyboardControl.UseVisualStyleBackColor = true;
        // 
        // btnMotionStop
        // 
        btnMotionStop.Enabled = false;
        btnMotionStop.Location = new Point(210, 151);
        btnMotionStop.Name = "btnMotionStop";
        btnMotionStop.Size = new Size(64, 28);
        btnMotionStop.TabIndex = 17;
        btnMotionStop.Text = "Stop";
        btnMotionStop.UseVisualStyleBackColor = true;
        // 
        // btnActionReturn
        // 
        btnActionReturn.Enabled = false;
        btnActionReturn.Location = new Point(282, 151);
        btnActionReturn.Name = "btnActionReturn";
        btnActionReturn.Size = new Size(76, 28);
        btnActionReturn.TabIndex = 23;
        btnActionReturn.Text = "Dock";
        btnActionReturn.UseVisualStyleBackColor = true;
        // 
        // lblStatus
        // 
        lblStatus.ForeColor = Color.FromArgb(55, 65, 81);
        lblStatus.Location = new Point(395, 66);
        lblStatus.Name = "lblStatus";
        lblStatus.Size = new Size(280, 26);
        lblStatus.TabIndex = 7;
        lblStatus.Text = "Signed out";
        lblStatus.TextAlign = ContentAlignment.MiddleLeft;
        // 
        // lblConnectionDiagnostics
        // 
        lblConnectionDiagnostics.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblConnectionDiagnostics.BorderStyle = BorderStyle.FixedSingle;
        lblConnectionDiagnostics.Font = new Font("Consolas", 9F);
        lblConnectionDiagnostics.Location = new Point(696, 58);
        lblConnectionDiagnostics.Name = "lblConnectionDiagnostics";
        lblConnectionDiagnostics.Size = new Size(380, 105);
        lblConnectionDiagnostics.TabIndex = 8;
        lblConnectionDiagnostics.Text = "Disconnected";
        lblConnectionDiagnostics.TextAlign = ContentAlignment.MiddleLeft;
        // 
        // videoHost
        // 
        videoHost.BackColor = Color.Black;
        videoHost.Controls.Add(videoView);
        videoHost.Controls.Add(_virtualJoystick);
        _virtualJoystick.Name = "_virtualJoystick";
        _virtualJoystick.Dock = DockStyle.Right;
        _virtualJoystick.Size = new Size(160, 430);
        _virtualJoystick.Visible = false;
        videoHost.Dock = DockStyle.Fill;
        videoHost.Location = new Point(0, 188);
        videoHost.Name = "videoHost";
        videoHost.Size = new Size(1100, 430);
        videoHost.TabIndex = 9;
        // 
        // videoView
        // 
        videoView.BackColor = Color.Black;
        videoView.Dock = DockStyle.Fill;
        videoView.Location = new Point(0, 0);
        videoView.Name = "videoView";
        videoView.Size = new Size(1100, 430);
        videoView.TabIndex = 1;
        // 
        // txtLog
        // 
        txtLog.BackColor = Color.FromArgb(249, 250, 251);
        txtLog.Dock = DockStyle.Bottom;
        txtLog.Font = new Font("Consolas", 9F);
        txtLog.Location = new Point(0, 618);
        txtLog.Multiline = true;
        txtLog.Name = "txtLog";
        txtLog.ReadOnly = true;
        txtLog.ScrollBars = ScrollBars.Vertical;
        txtLog.Size = new Size(1100, 122);
        txtLog.TabIndex = 2;
        // 
        // Form1
        // 
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1100, 740);
        Controls.Add(videoHost);
        Controls.Add(txtLog);
        Controls.Add(topPanel);
        MinimumSize = new Size(1118, 629);
        Name = "Form1";
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Enabot PC";
        topPanel.ResumeLayout(false);
        topPanel.PerformLayout();
        videoHost.ResumeLayout(false);
        ResumeLayout(false);
        PerformLayout();
    }
}
