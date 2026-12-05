namespace ActivityLogger;

internal sealed class SettingsDialog : Form
{
    private readonly NumericUpDown _idleMinutes;
    private readonly TextBox _hiddenTitles;
    private readonly CheckBox _startup;
    private readonly TextBox _oneDriveAccount;
    private readonly TextBox _oneDriveFolder;

    internal SettingsDialog(AppSettings settings, bool startup)
    {
        Text = "ActivityLogger の設定";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _idleMinutes = new NumericUpDown
        {
            Minimum = AppSettings.MinimumIdleMinutes,
            Maximum = AppSettings.MaximumIdleMinutes,
            Value = settings.IdleMinutes,
            Width = 75
        };
        _hiddenTitles = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = false,
            AcceptsReturn = true,
            Width = 340,
            Height = 100,
            Lines = settings.HiddenTitleProcesses
        };
        _startup = new CheckBox
        {
            Text = "Windowsへのサインイン時に自動起動する",
            AutoSize = true,
            Checked = startup,
            Margin = new Padding(3, 10, 3, 8)
        };
        _oneDriveAccount = new TextBox { Width = 340, Text = settings.OneDriveAccount };
        _oneDriveFolder = new TextBox { Width = 340, Text = settings.OneDriveFolder };

        var idle = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        idle.Controls.Add(Label("離席と判定する無入力時間"));
        idle.Controls.Add(_idleMinutes);
        idle.Controls.Add(Label("分"));

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right };
        var save = new Button { Text = "保存", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        AcceptButton = save;
        CancelButton = cancel;

        var fields = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(14) };
        fields.Controls.Add(idle);
        fields.Controls.Add(Label("ウィンドウタイトルを保存しないアプリ"));
        fields.Controls.Add(Label("実行ファイル名を1行に1つ入力します（例: outlook.exe）。"));
        fields.Controls.Add(_hiddenTitles);
        fields.Controls.Add(_startup);
        fields.Controls.Add(Label("OneDriveにサインインするアカウント"));
        fields.Controls.Add(_oneDriveAccount);
        fields.Controls.Add(Label("OneDrive内の既存フォルダー（例：日報/受付）"));
        fields.Controls.Add(_oneDriveFolder);
        fields.Controls.Add(buttons);
        Controls.Add(fields);
    }

    internal int IdleMinutes => (int)_idleMinutes.Value;
    internal string[] HiddenTitleProcesses => AppSettings.NormalizeProcesses(_hiddenTitles.Lines);
    internal bool StartAtLogon => _startup.Checked;
    internal string OneDriveAccount => _oneDriveAccount.Text.Trim();
    internal string OneDriveFolder => _oneDriveFolder.Text.Trim().Replace('\\', '/').Trim('/');

    private static Label Label(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 5, 3, 4)
    };
}
