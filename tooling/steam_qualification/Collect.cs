// Standalone entry for the same local report used in the game. Reuse Setup's
// Steam discovery, picker, language selection and async action flow.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Hkmp.Support;

namespace SeamlessCoop.Setup;

internal sealed class Collect : Form {
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _folder = new() { ReadOnly = true };
    private readonly TextBox _preview = new() {
        Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both,
        Font = new Font("Consolas", 10), BackColor = Color.FromArgb(14, 20, 32),
        ForeColor = Color.WhiteSmoke, BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Label _header = new(), _hint = new(), _caption = new();
    private readonly Button _browse = new(), _make = new(), _save = new(), _open = new();
    private readonly Dictionary<string, string[]> _texts = new();
    private Report _report;
    private bool _busy;
    private string _result;

    [STAThread]
    public static void Main() {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Collect());
    }

    internal Collect() {
        foreach (var resource in new[] { "labels", "help" }) {
            using var reader = new StreamReader(typeof(Collect).Assembly.GetManifestResourceStream(resource));
            var rows = new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(reader.ReadToEnd());
            foreach (var row in rows)
                if (resource == "labels" || row.Key == "helpFeedback" || row.Key.StartsWith("report", StringComparison.Ordinal))
                    _texts[row.Key] = row.Value;
        }
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(764, 536);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.FromArgb(21, 29, 45);
        ForeColor = Color.WhiteSmoke;
        AutoScaleMode = AutoScaleMode.Dpi;
        void Add(Control c, int x, int y, int w, int h) {
            c.SetBounds(x, y, w, h);
            Controls.Add(c);
        }
        _header.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
        _hint.ForeColor = Color.LightSkyBlue;
        Add(_header, 24, 18, 500, 42);
        Add(_language, 558, 23, 182, 38);
        Add(_caption, 26, 68, 706, 27);
        Add(_folder, 26, 101, 544, 32);
        Add(_browse, 581, 98, 159, 34);
        Add(_preview, 26, 148, 714, 238);
        Add(_hint, 26, 402, 714, 56);
        Add(_make, 26, 467, 216, 44);
        Add(_save, 252, 467, 210, 44);
        Add(_open, 472, 467, 268, 44);
        foreach (var button in new[] { _browse, _make, _save, _open }) {
            button.FlatStyle = FlatStyle.Flat;
            button.UseMnemonic = false;
        }
        _language.Items.AddRange(_texts["language"]);
        _language.SelectedIndex = PlayerLanguage.Load();
        _language.SelectedIndexChanged += (_, _) => RefreshText();
        try { _folder.Text = GameFiles.FindGameDirs().FirstOrDefault() ?? ""; }
        catch (Exception) { /* The picker and startup logs still work. */ }
        _browse.Click += (_, _) => {
            using var picker = new FolderBrowserDialog { ShowNewFolderButton = false };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            _folder.Text = picker.SelectedPath;
            _report = null;
            _preview.Clear();
            _result = null;
            RefreshText();
        };
        _make.Click += async (_, _) => await Run(false);
        _save.Click += async (_, _) => await Run(true);
        _open.Click += (_, _) => {
            try {
                Process.Start(new ProcessStartInfo(Report.Folder(Report.Home)) { UseShellExecute = true });
            } catch (Exception) { _result = "reportFail"; RefreshText(); }
        };
        RefreshText();
    }

    private void RefreshText() {
        string Pick(string key) => _texts[key][_language.SelectedIndex];
        Text = Pick("title");
        _header.Text = Pick("helpFeedback");
        _caption.Text = Pick("folder");
        _browse.Text = Pick("browse");
        _make.Text = Pick("reportPreview");
        _save.Text = Pick("reportSave");
        _open.Text = Pick("reportFolder");
        _hint.Text = Pick(_busy ? "reportBusy" : _result ?? "reportPrivate");
        if (!_busy && _result == null && _report?.RepairViews == true)
            _hint.Text = Pick("reportViewsRepair") + Environment.NewLine + _hint.Text;
        _make.Enabled = _browse.Enabled = _open.Enabled = !_busy;
        _save.Enabled = !_busy && _report != null && _result != "reportSaved";
        _make.BackColor = _report == null ? Color.FromArgb(45, 102, 152) : BackColor;
        _save.BackColor = _save.Enabled ? Color.FromArgb(45, 102, 152) : BackColor;
    }

    private async Task Run(bool save) {
        if (_busy || save && _report == null) return;
        var folder = _folder.Text;
        _busy = true;
        _result = null;
        RefreshText();
        try {
            if (save) {
                await Task.Run(() => _report.Export(Report.Home));
                _result = "reportSaved";
            } else {
                _report = null;
                _preview.Clear();
                var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @"AppData\LocalLow\Team Cherry\Hollow Knight");
                _report = await Task.Run(() => Report.Prepare(folder, Report.Home, native));
                if (!IsDisposed) _preview.Text = _report.Body.Replace("\r\n", "\n").Replace("\n", "\r\n");
            }
        } catch (ReportFullException) { _result = "reportFull"; }
          catch (Exception) { _result = "reportFail"; }
        finally {
            _busy = false;
            if (!IsDisposed) RefreshText();
        }
    }
}
