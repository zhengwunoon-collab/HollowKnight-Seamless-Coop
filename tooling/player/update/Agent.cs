using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// This helper is built with csc directly. Opt in to the platform HTTPS
// defaults for the framework we target, just as an SDK project would.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]

namespace SeamlessCoop.Setup;

// Only the locally built, pinned helper starts. The game passes a mode, a
// track, a source number and a digest. No command or URL comes from a server.
internal static class Agent {
    private static byte[] Resource(string key) {
        using var stream = typeof(Agent).Assembly.GetManifestResourceStream(key);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void Reply(string status) => Console.WriteLine(status);

    [STAThread]
    private static int Main(string[] args) {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            new AssemblyName(e.Name).Name == "BouncyCastle.Cryptography" ? Assembly.Load(Resource("bc")) : null;
        Policy policy = null;
        var locale = 0;
        var installing = false;
        try {
            policy = new JavaScriptSerializer().Deserialize<Policy>(Encoding.UTF8.GetString(Resource("policy")));
            if (args.Length != 6 || !int.TryParse(args[3], out locale) || locale < 0 || locale >= 11) return 2;
            var game = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\.."));
            var update = new Update(policy, game, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                args[1], p => Reply("progress " + p));
            var id = args[4] == "-" ? null : args[4];
            switch (args[0]) {
                case "check":
                case "fetch":
                    if ((args[0] == "fetch") != (id != null)) return 2;
                    update.Online(id, args[2] == "1");
                    break;
                case "offline":
                    using (var pick = new OpenFileDialog { Filter = "*.scupdate|*.scupdate", RestoreDirectory = true }) {
                        if (pick.ShowDialog() != DialogResult.OK) {
                            Reply("cancel");
                            return 0;
                        }
                        using var stream = File.OpenRead(pick.FileName);
                        update.Offline(stream);
                    }
                    break;
                case "apply":
                case "restart":
                    installing = true;
                    using (var gameProcess = Process.GetProcessById(int.Parse(args[5]))) {
                        if (gameProcess.ProcessName != "hollow_knight") throw new Failure("close");
                        Reply("waiting");
                        if (!gameProcess.WaitForExit(120000)) throw new Failure("close");
                    }
                    update.Apply(id);
                    Hkmp.Support.LastOperation.Write(true, "success");
                    if (args[0] == "restart") {
                        try {
                            Process.Start(new ProcessStartInfo("steam://rungameid/367520") { UseShellExecute = true });
                            return 0;
                        } catch (System.ComponentModel.Win32Exception) { }
                    }
                    MessageBox.Show(policy.Complete[locale], policy.Title[locale]);
                    return 0;
                default: return 2;
            }
            var offer = update.Offer;
            Reply("offer " + offer.Id + " " + offer.Version + " " + update.Bytes + " " +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(offer.Notes[locale])));
            return 0;
        } catch (Exception e) {
            if (installing) {
                Hkmp.Support.LastOperation.Write(true, e is Failure failure ? failure.Message : "failed");
                MessageBox.Show(policy.Failed[locale], policy.Title[locale]);
            }
            else Reply("error " + (e is Failure f ? f.Message :
                e is System.Net.WebException ? "network" : "failed"));
            return 1;
        }
    }
}
