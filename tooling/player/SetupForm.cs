using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SeamlessCoop.Setup;

// Adapted from HKMultiplayerMOD SetupForm.Browse and async install/uninstall,
// af1e0ef0, MIT, Yesid Robayo. No network updater or launch override.
internal sealed class SetupForm : Form {
    private readonly Dictionary<string, string[]> _texts = Plan.Read<Dictionary<string, string[]>>("labels");
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _folder = new();
    private readonly Label _title = new(), _caption = new(), _status = new(), _detail = new();
    private readonly Label _douyin = new(), _xiaohongshu = new();
    private readonly Button _browse = new(), _install = new(), _remove = new();
    private readonly CheckBox _hornet = new();
    private readonly Button _selectSilk = new();
    private readonly Label _silkFolder = new();
    private string _silkPath = HornetInstall.Find();
    private bool _busy;
    private string _resultKey, _resultItem;

    private readonly bool _manual = Plan.Read<Plan>("plan").manual;
    private string L(string key, string item = "") => string.Format(_texts[key][Math.Max(0, _language.SelectedIndex)], item);

    [STAThread]
    internal static void Main() {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
    }

    internal SetupForm() {
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(670, 457);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.FromArgb(21, 29, 45);
        ForeColor = Color.WhiteSmoke;
        AutoScaleMode = AutoScaleMode.Dpi;
        void Add(Control c, int x, int y, int w, int h) {
            c.SetBounds(x, y, w, h);
            if (c is Label label) {
                label.UseMnemonic = false;
                label.AutoEllipsis = true;
            }
            Controls.Add(c);
        }
        _title.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
        Add(_title, 26, 24, 454, 48);
        Add(_language, 495, 28, 147, 36);
        Add(_caption, 28, 86, 606, 28);
        Add(_folder, 28, 117, 453, 32);
        Add(_browse, 490, 114, 152, 34);
        Add(_detail, 28, 166, 614, 78);
        Add(_hornet, 28, 244, 453, 32);
        Add(_selectSilk, 490, 244, 152, 32);
        Add(_silkFolder, 28, 280, 614, 26);
        _silkFolder.ForeColor = Color.LightSteelBlue;
        Add(_status, 28, 375, 614, 63);
        var small = new Font(Font.FontFamily, 9);
        void Contact(Label label, string resource, int y) {
            using var stream = typeof(SetupForm).Assembly.GetManifestResourceStream(resource);
            using var source = new Bitmap(stream);
            var icon = new PictureBox { Image = new Bitmap(source), SizeMode = PictureBoxSizeMode.Zoom };
            icon.Disposed += (_, _) => icon.Image.Dispose();
            Add(icon, 31, y + 2, 20, 20);
            label.Font = small;
            label.TextAlign = ContentAlignment.MiddleLeft;
            Add(label, 55, y, 216, 24);
        }
        Contact(_douyin, "douyin.png", 375);
        Contact(_xiaohongshu, "xiaohongshu.png", 401);
        const string links = "Instagram @zhengwunoon   ·   github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop";
        Add(new Label { Text = links, Font = small, ForeColor = Color.FromArgb(183, 198, 218),
            TextAlign = ContentAlignment.MiddleLeft }, 28, 428, 614, 22);
        Add(_remove, 274, 383, 178, 43);
        Add(_install, 464, 383, 178, 43);
        _status.ForeColor = Color.LightSkyBlue;
        foreach (var button in new[] { _browse, _install, _remove, _selectSilk }) {
            button.FlatStyle = FlatStyle.Flat;
            var active = button == _install ? Color.FromArgb(45, 102, 152) : BackColor;
            button.BackColor = active;
            // Windows draws disabled captions dark. Keep them legible against the panel.
            button.EnabledChanged += (_, _) => button.BackColor =
                button.Enabled ? active : Color.FromArgb(149, 162, 178);
        }
        _language.Items.AddRange(_texts["language"]);
        _language.SelectedIndex = PlayerLanguage.Load();
        _language.SelectedIndexChanged += (_, _) => RefreshText();
        _language.SelectionChangeCommitted += (_, _) => PlayerLanguage.Save(_language.SelectedIndex);
        _folder.TextChanged += (_, _) => {
            var game = GameFiles.ToGameDir(_folder.Text);
            _hornet.Checked = HornetInstall.Installed(game);
            _silkPath = HornetInstall.ExistingPath(game) ?? HornetInstall.Find();
            _resultKey = _resultItem = null;
            RefreshText();
        };
        _hornet.CheckedChanged += (_, _) => { _resultKey = null; RefreshText(); };
        _selectSilk.Click += (_, _) => {
            using var dialog = new FolderBrowserDialog { Description = L("silkFolder"), ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            _silkPath = dialog.SelectedPath;
            _resultKey = null;
            _hornet.Checked = true;
            RefreshText();
        };
        _browse.Click += (_, _) => Browse();
        _install.Click += async (_, _) => await Run(false);
        _remove.Click += async (_, _) => await Run(true);
        FormClosing += (_, e) => e.Cancel = _busy;
        var found = GameFiles.FindGameDirs();
        if (found.Count == 1) _folder.Text = found[0];
        RefreshText();
    }

    private void RefreshText() {
        _title.Text = L("title");
        Text = _title.Text + "  " + Application.ProductVersion;
        _caption.Text = L("folder");
        _detail.Text = L("detail");
        _hornet.Text = L("enableHornet");
        _selectSilk.Text = L("silkFolder");
        _silkFolder.Text = _hornet.Checked ? HornetInstall.Valid(_silkPath) ? _silkPath : L("silkMissing") : "";
        _douyin.Text = L("creatorDouyin", "zwnoon");
        _xiaohongshu.Text = L("creatorXiaohongshu", "4162386406");
        _browse.Text = L("browse");
        _remove.Text = L("remove");
        var game = GameFiles.ToGameDir(_folder.Text);
        _remove.Enabled = game != null && File.Exists(Path.Combine(game, Installer.Backup, "installed.json"));
        _remove.Visible = _remove.Enabled;
        _install.Text = L(_remove.Enabled ? "update" : _manual ? "prepare" : "install");
        _install.Enabled = game != null && (!_hornet.Checked || HornetInstall.Valid(_silkPath));
        _status.Text = _resultKey == null
            ? L(game == null ? "choose" : _remove.Enabled ? "installed" : "ready")
            : L(_resultKey, _resultItem);
    }

    private void Browse() {
        using var dialog = new FolderBrowserDialog {
            Description = L("choose"), ShowNewFolderButton = false
        };
        if (_folder.Text.Length > 0 && Directory.Exists(_folder.Text)) dialog.SelectedPath = _folder.Text;
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _folder.Text = GameFiles.ToGameDir(dialog.SelectedPath) ?? dialog.SelectedPath;
    }

    private bool ConfirmReplacement(string names) => (bool)Invoke(new Func<bool>(() =>
        MessageBox.Show(this, L("replaceDependencies", names), Text, MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes));

    private async Task Run(bool remove) {
        if (remove && MessageBox.Show(this, L("confirm"), Text, MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var folder = _folder.Text;
        _busy = true;
        _status.Text = L("working");
        Enabled = false;
        _resultItem = null;
        try {
            var installer = new Installer(folder, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"));
            installer.SilksongPath = _hornet.Checked ? _silkPath ?? "" : null;
            installer.ConfirmReplacement = ConfirmReplacement;
            installer.PreparingViews = () => Invoke(new Action(() => _status.Text = L("preparingViews")));
            await Task.Run(() => installer.Run(remove));
            if (remove) _hornet.Checked = false;
            _resultKey = remove ? "removed" : installer.PrepareOnly ? "prepared" : "success";
        } catch (OperationCanceledException) {
            _resultKey = null;
        } catch (Failure e) {
            _resultKey = e.Message;
            _resultItem = e.Item;
        } catch (PathTooLongException) {
            _resultKey = "shortPath";
        } catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) {
            _resultKey = "fileBusy";
        } catch (UnauthorizedAccessException) {
            _resultKey = "permission";
        } catch (Exception e) {
            _resultKey = "failed";
            _resultItem = "0x" + e.HResult.ToString("X8");
        } finally {
            if (_resultKey != null) Hkmp.Support.LastOperation.Write(false, _resultKey is "shortPath" or "fileBusy" ? "failed" : _resultKey);
            _busy = false;
            Enabled = true;
            RefreshText();
        }
    }
}
