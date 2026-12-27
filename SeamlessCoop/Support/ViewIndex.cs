using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Hkmp.Support;

// Both the spectator and the manual report read only the bounded directory here.
internal static class ViewIndex {
    internal const string FileName = "SeamlessViews.bin";

    internal static Dictionary<string, (long Offset, int Size)> Read(BinaryReader file) {
        if (file.ReadUInt32() is not (0x3132324d or 0x3232324d)) throw new InvalidDataException();
        var count = file.ReadInt32();
        if (count is < 1 or > 2048) throw new InvalidDataException();
        var index = new Dictionary<string, (long Offset, int Size)>(count);
        for (var i = 0; i < count; i++) {
            var entry = Encoding.ASCII.GetString(file.ReadBytes(file.ReadByte()));
            var size = file.ReadInt32();
            if (size <= 0 || size > 16777216 || size > file.BaseStream.Length - file.BaseStream.Position ||
                index.ContainsKey(entry)) throw new InvalidDataException();
            index.Add(entry, (file.BaseStream.Position, size));
            file.BaseStream.Position += size;
        }
        return index;
    }
}
