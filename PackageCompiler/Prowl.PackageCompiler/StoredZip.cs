// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Prowl.Editor.Packages;

// ZipArchive records the host OS and deflate differs by build, so the archive is written by hand.
internal static class StoredZip
{
    private const ushort Version = 20, Utf8Flag = 0x0800, Date = 0x0021;

    public static byte[] Write(IReadOnlyList<(string Name, byte[] Data)> files)
    {
        var body = new MemoryStream();
        var directory = new MemoryStream();
        var writer = new BinaryWriter(body);
        var index = new BinaryWriter(directory);

        foreach ((string name, byte[] data) in files)
        {
            byte[] path = Encoding.UTF8.GetBytes(name);
            uint crc = Crc32(data);
            uint offset = (uint)body.Position;

            writer.Write(0x04034b50u);
            WriteCommon(writer, crc, data.Length, path.Length);
            writer.Write(path);
            writer.Write(data);

            index.Write(0x02014b50u);
            index.Write(Version);
            WriteCommon(index, crc, data.Length, path.Length);
            index.Write((ushort)0); // comment
            index.Write((ushort)0); // disk
            index.Write((ushort)0); // internal attributes
            index.Write(0u);        // external attributes
            index.Write(offset);
            index.Write(path);
        }

        uint start = (uint)body.Position;
        writer.Write(directory.ToArray());
        writer.Write(0x06054b50u);
        writer.Write(0u);
        writer.Write((ushort)files.Count);
        writer.Write((ushort)files.Count);
        writer.Write((uint)directory.Length);
        writer.Write(start);
        writer.Write((ushort)0);
        return body.ToArray();
    }

    private static void WriteCommon(BinaryWriter w, uint crc, int length, int nameLength)
    {
        w.Write(Version);
        w.Write(Utf8Flag);
        w.Write((ushort)0); // stored
        w.Write((ushort)0); // time
        w.Write(Date);
        w.Write(crc);
        w.Write((uint)length);
        w.Write((uint)length);
        w.Write((ushort)nameLength);
        w.Write((ushort)0); // extra
    }

    private static readonly uint[] s_crcTable = CrcTable();

    private static uint[] CrcTable()
    {
        var table = new uint[256];
        for (uint b = 0; b < table.Length; b++)
        {
            uint crc = b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
            table[b] = crc;
        }
        return table;
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data) crc = (crc >> 8) ^ s_crcTable[(byte)(crc ^ b)];
        return ~crc;
    }
}
