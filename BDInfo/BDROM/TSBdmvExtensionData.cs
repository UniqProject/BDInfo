//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

#nullable enable

using System.Buffers.Binary;

namespace BDInfoLib.BDROM;

internal static class TSBdmvExtensionData
{
    internal delegate void ExtensionEntryHandler(ushort id1, ushort id2, ReadOnlySpan<byte> entryData);

    // BD-ROM Part 3 ExtensionData() container (shared by index.bdmv, *.mpls, and *.clpi):
    //   uint32 length
    //   uint32 data_block_start_address (relative to start of ExtensionData)
    //   uint24 reserved
    //   uint8  number_of_ext_data_entries
    //   for each entry (12 bytes):
    //     uint16 ID1
    //     uint16 ID2
    //     uint32 ext_data_start_address (relative to start of ExtensionData)
    //     uint32 ext_data_length
    internal static void Parse(
        ReadOnlySpan<byte> fileData,
        int extensionStartAddress,
        ExtensionEntryHandler handler)
    {
        if (extensionStartAddress <= 0 || extensionStartAddress > fileData.Length - 12)
            return;

        var extBlock = fileData[extensionStartAddress..];
        var extLength = BinaryPrimitives.ReadUInt32BigEndian(extBlock[..4]);
        if (extLength == 0)
            return;

        var totalBlockLength = (ulong)extLength + 4UL <= (ulong)extBlock.Length
            ? (int)(extLength + 4U)
            : extBlock.Length;
        extBlock = extBlock[..totalBlockLength];
        if (extBlock.Length < 12)
            return;

        var entryCount = extBlock[11];
        var headerBytes = 12 + entryCount * 12;
        if (entryCount == 0 || headerBytes > extBlock.Length)
            return;

        for (var i = 0; i < entryCount; i++)
        {
            var entryHeader = extBlock.Slice(12 + i * 12, 12);
            var id1 = BinaryPrimitives.ReadUInt16BigEndian(entryHeader[..2]);
            var id2 = BinaryPrimitives.ReadUInt16BigEndian(entryHeader.Slice(2, 2));
            var entryStart = BinaryPrimitives.ReadUInt32BigEndian(entryHeader.Slice(4, 4));
            var entryLength = BinaryPrimitives.ReadUInt32BigEndian(entryHeader.Slice(8, 4));

            if (entryLength == 0 ||
                entryStart < (uint)headerBytes ||
                (ulong)entryStart + entryLength > (ulong)extBlock.Length)
            {
                continue;
            }

            handler(id1, id2, extBlock.Slice((int)entryStart, (int)entryLength));
        }
    }
}
