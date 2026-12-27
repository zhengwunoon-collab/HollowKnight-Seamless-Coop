using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using static SeamlessCoop.Setup.GameFiles;

namespace SeamlessCoop.Setup;

internal sealed class Failure : Exception {
    internal readonly string Item;
    internal Failure(string key, string item = "") : base(key) => Item = item;
}

// Installer and incremental updates share the same mutex, write set and undo log.
// Adapted from HKMultiplayerMOD Updater.Swap (MIT, Yesid Robayo). Keep the old
// bytes until the receipt and inventory have been verified, even on process loss.
internal sealed class Transaction {
    private readonly string _root;
    private readonly HashSet<string> _allowed;
    internal bool Pending => Directory.Exists(_root);
    private const string Format = "SeamlessCoop transaction v1";
    private string Marker => Path.Combine(_root, "owner");
    private string Ledger => Path.Combine(_root, "undo");
    private string Slot(int index, string suffix) => Path.Combine(_root, index + suffix);

    internal static void Exclusive(Action work) {
        using var gate = new Mutex(false, @"Local\SeamlessCoopSetup");
        try {
            if (!gate.WaitOne(0)) throw new Failure("busy");
        } catch (AbandonedMutexException) { /* This thread now owns recovery. */ }
        try { work(); }
        finally { gate.ReleaseMutex(); }
    }

    internal static void CheckPath(string path) {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) {
            try {
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new Failure("link", dir.Name);
            } catch (FileNotFoundException) {
            } catch (DirectoryNotFoundException) {
            }
        }
    }

    internal Transaction(string game, IEnumerable<string> allowed) {
        _root = Path.Combine(game, "SeamlessCoop-Recovery");
        _allowed = new HashSet<string>(allowed, StringComparer.Ordinal);
        CheckPath(_root);
    }

    private static string Digest(string file) {
        CheckPath(file);
        return File.Exists(file) ? Sha256(file) : "-";
    }

    private static void Copy(string source, string target) {
        using var input = File.OpenRead(source);
        using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    // The journal is never a source of new path authority. Only exact paths
    // derived from the installed layout and the local, embedded plan are valid.
    internal void Recover() {
        CheckPath(_root);
        if (!Directory.Exists(_root)) return;
        CheckPath(Marker);
        if (!File.Exists(Marker) || File.ReadAllText(Marker) != Format) throw new Failure("receipt");
        CheckPath(Ledger);
        if (File.Exists(Ledger)) {
            var rows = File.ReadAllLines(Ledger);
            var seen = new HashSet<string>();
            if (rows.Length > _allowed.Count) throw new Failure("receipt");
            for (var i = rows.Length - 1; i >= 0; i--) {
                var cols = rows[i].Split('|');
                if (cols.Length != 3 || !_allowed.Contains(cols[0]) || !seen.Add(cols[0]))
                    throw new Failure("receipt");
                var live = Digest(cols[0]);
                if (live != cols[1] && live != cols[2] || Digest(Slot(i, ".old")) != cols[1])
                    throw new Failure("changed", Path.GetFileName(cols[0]));
            }
            for (var i = rows.Length - 1; i >= 0; i--) {
                var cols = rows[i].Split('|');
                var path = cols[0];
                if (Digest(path) == cols[1]) continue;
                if (cols[1] == "-") File.Delete(path);
                else {
                    var incoming = Slot(i, ".new");
                    CheckPath(incoming);
                    File.Delete(incoming);
                    Copy(Slot(i, ".old"), incoming);
                    if (File.Exists(path)) File.Replace(incoming, path, null);
                    else File.Move(incoming, path);
                }
                if (Digest(path) != cols[1]) throw new Failure("receipt");
            }
            File.Delete(Ledger);
        }
        Cleanup();
    }

    private void Cleanup() {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.GetFiles(_root)) {
            var name = Path.GetFileName(file);
            if (name == "owner") continue;
            if (name != "writing" && !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[0-9]{1,3}\.(old|new)\z"))
                throw new Failure("receipt");
            CheckPath(file);
            File.Delete(file);
        }
        File.Delete(Marker);
        Directory.Delete(_root);
    }

    internal void Write(List<KeyValuePair<string, string>> changes, Action verify,
        IReadOnlyDictionary<string, string> originals = null) {
        if (Directory.Exists(_root)) throw new Failure("receipt");
        Directory.CreateDirectory(_root);
        using (var marker = File.Open(Marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            var bytes = Encoding.ASCII.GetBytes(Format);
            marker.Write(bytes, 0, bytes.Length);
            marker.Flush(true);
        }
        try {
            var rows = new List<string>();
            var expected = new Dictionary<string, string>();
            foreach (var pair in changes) {
                if (!_allowed.Contains(pair.Key) || expected.ContainsKey(pair.Key)) throw new Failure("receipt");
                var old = Digest(pair.Key);
                // Setup may spend seconds building the platform or waiting for consent.
                // Bind each write to that check, including paths that were absent.
                if (originals != null && old != (originals.TryGetValue(pair.Key, out var hash) ? hash : "-"))
                    throw new Failure("changed", Path.GetFileName(pair.Key));
                var next = pair.Value == null ? "-" : Digest(pair.Value);
                if (pair.Value != null && next == "-") throw new Failure("payload");
                if (old == next) continue;
                var i = rows.Count;
                if (old != "-") Copy(pair.Key, Slot(i, ".old"));
                if (next != "-") Copy(pair.Value, Slot(i, ".new"));
                if (Digest(Slot(i, ".old")) != old || Digest(Slot(i, ".new")) != next) throw new Failure("payload");
                rows.Add(pair.Key + "|" + old + "|" + next);
                expected.Add(pair.Key, next);
            }
            var writing = Path.Combine(_root, "writing");
            using (var output = File.Open(writing, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                var bytes = Encoding.UTF8.GetBytes(string.Join("\n", rows));
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
            }
            File.Move(writing, Ledger);
            for (var i = 0; i < rows.Count; i++) {
                var cols = rows[i].Split('|');
                var path = cols[0];
                if (Digest(path) != cols[1]) throw new Failure("changed", Path.GetFileName(path));
                if (cols[2] == "-") File.Delete(path);
                else if (cols[1] != "-") File.Replace(Slot(i, ".new"), path, null);
                else {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.Move(Slot(i, ".new"), path);
                }
            }
            if (expected.Any(pair => Digest(pair.Key) != pair.Value)) throw new Failure("payload");
            verify();
            File.Delete(Ledger);
        } catch {
            Recover();
            throw;
        }
        Cleanup();
    }
}
