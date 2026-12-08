using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace RevitMCP.Shared.ModelFiles
{
    /// <summary>
    /// Minimal reader for OLE Compound File Binary containers - the format Revit uses for
    /// .rvt/.rfa/.rte/.rft in every version up to 2027. It only needs to pull one small named
    /// stream out of a model file, so it works without Revit installed and without opening the model.
    /// </summary>
    internal static class CompoundDocumentReader
    {
        private const int HeaderSize = 512;
        private const int DirectoryEntrySize = 128;
        private const int MaxChainSectors = 1 << 20;
        private const int MaxFatEntries = 1 << 22;
        private const int MaxDirectoryBytes = 8 * 1024 * 1024;
        private const int MaxMiniStreamBytes = 64 * 1024 * 1024;

        private static readonly byte[] Signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        public static bool IsCompoundDocument(byte[] header)
        {
            if (header == null || header.Length < Signature.Length)
            {
                return false;
            }

            for (int i = 0; i < Signature.Length; i++)
            {
                if (header[i] != Signature[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Reads a named stream from a compound document. Returns null with a human-readable
        /// reason when the file is not a compound document or the stream is missing.
        /// </summary>
        public static byte[]? TryReadStream(string path, string streamName, int maxBytes, out string? error)
        {
            error = null;
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return ReadStream(file, streamName, maxBytes, out error);
                }
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        private static byte[]? ReadStream(FileStream file, string streamName, int maxBytes, out string? error)
        {
            error = null;

            if (file.Length < HeaderSize)
            {
                error = "File is smaller than a compound document header.";
                return null;
            }

            byte[] header = ReadAt(file, 0, HeaderSize);
            if (!IsCompoundDocument(header))
            {
                error = "File is not an OLE compound document.";
                return null;
            }

            int sectorShift = BitConverter.ToUInt16(header, 0x1E);
            int miniSectorShift = BitConverter.ToUInt16(header, 0x20);
            if (sectorShift < 7 || sectorShift > 12 || miniSectorShift < 4 || miniSectorShift > 8)
            {
                error = $"Unsupported sector size (sector shift {sectorShift}).";
                return null;
            }

            int sectorSize = 1 << sectorShift;
            int miniSectorSize = 1 << miniSectorShift;
            int miniStreamCutoff = BitConverter.ToInt32(header, 0x38);
            int firstDirectorySector = BitConverter.ToInt32(header, 0x30);
            int firstMiniFatSector = BitConverter.ToInt32(header, 0x3C);
            int numberOfMiniFatSectors = BitConverter.ToInt32(header, 0x40);
            int firstDifatSector = BitConverter.ToInt32(header, 0x44);

            if (!TryReadFat(file, header, sectorSize, firstDifatSector, out List<int> fat, out error))
            {
                return null;
            }

            byte[]? directory = ReadChain(file, fat, firstDirectorySector, sectorSize, MaxDirectoryBytes, out error);
            if (directory == null)
            {
                return null;
            }

            var entries = ParseDirectory(directory);
            DirectoryEntry? root = entries.Find(e => e.Type == 5);
            if (root == null)
            {
                error = "Compound document has no root entry.";
                return null;
            }

            byte[]? miniStream = null;
            List<int>? miniFat = null;

            foreach (DirectoryEntry entry in entries)
            {
                if (entry.Type != 2 || !string.Equals(entry.Name, streamName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.Size <= 0)
                {
                    return Array.Empty<byte>();
                }

                long size = Math.Min(entry.Size, maxBytes < 0 ? entry.Size : Math.Min(entry.Size, maxBytes));
                if (size <= 0)
                {
                    return Array.Empty<byte>();
                }

                if (entry.Size < miniStreamCutoff)
                {
                    if (miniStream == null)
                    {
                        miniStream = ReadChain(file, fat, root.StartSector, sectorSize, MaxMiniStreamBytes, out error)
                                      ?? Array.Empty<byte>();
                        miniFat = ReadMiniFat(file, fat, firstMiniFatSector, numberOfMiniFatSectors, sectorSize, out error);
                    }

                    if (miniFat == null)
                    {
                        return null;
                    }

                    return ReadMiniChain(miniStream, miniFat, entry.StartSector, miniSectorSize, size, out error);
                }

                byte[]? data = ReadChain(file, fat, entry.StartSector, sectorSize, size, out error);
                if (data == null)
                {
                    return null;
                }

                return TrimTo(data, size);
            }

            error = $"Stream '{streamName}' was not found in the compound document.";
            return null;
        }

        private static bool TryReadFat(FileStream file, byte[] header, int sectorSize, int firstDifatSector, out List<int> fat, out string? error)
        {
            error = null;
            var fatSectorIds = new List<int>();

            for (int i = 0; i < 109; i++)
            {
                int sector = BitConverter.ToInt32(header, 0x4C + (i * 4));
                if (sector >= 0)
                {
                    fatSectorIds.Add(sector);
                }
            }

            int difatSector = firstDifatSector;
            int guard = 0;
            while (difatSector >= 0 && guard++ < MaxChainSectors)
            {
                byte[]? difat = ReadSector(file, difatSector, sectorSize, out error);
                if (difat == null)
                {
                    fat = new List<int>();
                    return false;
                }

                int entries = (sectorSize / 4) - 1;
                for (int i = 0; i < entries; i++)
                {
                    int sector = BitConverter.ToInt32(difat, i * 4);
                    if (sector >= 0)
                    {
                        fatSectorIds.Add(sector);
                    }
                }

                difatSector = BitConverter.ToInt32(difat, entries * 4);
            }

            fat = new List<int>();
            foreach (int sectorId in fatSectorIds)
            {
                byte[]? sector = ReadSector(file, sectorId, sectorSize, out error);
                if (sector == null)
                {
                    return false;
                }

                for (int i = 0; i < sectorSize / 4; i++)
                {
                    fat.Add(BitConverter.ToInt32(sector, i * 4));
                }

                if (fat.Count > MaxFatEntries)
                {
                    error = "FAT is implausibly large.";
                    return false;
                }
            }

            if (fat.Count == 0)
            {
                error = "Compound document has an empty FAT.";
                return false;
            }

            return true;
        }

        private static List<int>? ReadMiniFat(FileStream file, List<int> fat, int firstMiniFatSector, int numberOfMiniFatSectors, int sectorSize, out string? error)
        {
            error = null;
            if (numberOfMiniFatSectors <= 0 || firstMiniFatSector < 0)
            {
                return new List<int>();
            }

            int maxBytes = numberOfMiniFatSectors * sectorSize;
            byte[]? data = ReadChain(file, fat, firstMiniFatSector, sectorSize, maxBytes, out error);
            if (data == null)
            {
                return null;
            }

            var miniFat = new List<int>(data.Length / 4);
            for (int i = 0; i + 4 <= data.Length; i += 4)
            {
                miniFat.Add(BitConverter.ToInt32(data, i));
            }

            return miniFat;
        }

        private static byte[]? ReadMiniChain(byte[] miniStream, List<int> miniFat, int startSector, int miniSectorSize, long maxBytes, out string? error)
        {
            error = null;
            var output = new MemoryStream();
            int sector = startSector;
            int guard = 0;

            while (sector >= 0 && output.Length < maxBytes)
            {
                if (guard++ > MaxChainSectors)
                {
                    error = "Mini FAT chain is cyclic or too long.";
                    return null;
                }

                long offset = (long)sector * miniSectorSize;
                if (offset < 0 || offset >= miniStream.Length)
                {
                    error = $"Mini sector {sector} is outside the mini stream.";
                    return null;
                }

                int available = (int)Math.Min(miniSectorSize, miniStream.Length - offset);
                int wanted = (int)Math.Min(available, maxBytes - output.Length);
                output.Write(miniStream, (int)offset, wanted);

                sector = sector < miniFat.Count ? miniFat[sector] : -1;
            }

            if (output.Length == 0 && maxBytes > 0)
            {
                error = "Mini stream chain is empty.";
                return null;
            }

            return output.ToArray();
        }

        private static byte[]? ReadChain(FileStream file, List<int> fat, int startSector, int sectorSize, long maxBytes, out string? error)
        {
            error = null;
            if (startSector < 0)
            {
                return Array.Empty<byte>();
            }

            var output = new MemoryStream();
            int sector = startSector;
            int guard = 0;

            while (sector >= 0 && output.Length < maxBytes)
            {
                if (guard++ > MaxChainSectors)
                {
                    error = "FAT chain is cyclic or too long.";
                    return null;
                }

                if (sector >= fat.Count)
                {
                    error = $"Sector {sector} is outside the FAT.";
                    return null;
                }

                byte[]? data = ReadSector(file, sector, sectorSize, out error);
                if (data == null)
                {
                    return null;
                }

                int wanted = (int)Math.Min(sectorSize, maxBytes - output.Length);
                output.Write(data, 0, wanted);
                sector = fat[sector];
            }

            return output.ToArray();
        }

        private static byte[]? ReadSector(FileStream file, int sector, int sectorSize, out string? error)
        {
            error = null;
            long offset = ((long)sector + 1) * sectorSize;
            if (offset < 0 || offset + sectorSize > file.Length)
            {
                error = $"Sector {sector} lies outside the file.";
                return null;
            }

            return ReadAt(file, offset, sectorSize);
        }

        private static byte[] ReadAt(FileStream file, long offset, int count)
        {
            file.Seek(offset, SeekOrigin.Begin);
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int chunk = file.Read(buffer, read, count - read);
                if (chunk <= 0)
                {
                    break;
                }

                read += chunk;
            }

            if (read == count)
            {
                return buffer;
            }

            byte[] trimmed = new byte[read];
            Array.Copy(buffer, trimmed, read);
            return trimmed;
        }

        private static List<DirectoryEntry> ParseDirectory(byte[] directory)
        {
            var entries = new List<DirectoryEntry>();
            for (int offset = 0; offset + DirectoryEntrySize <= directory.Length; offset += DirectoryEntrySize)
            {
                int nameLength = BitConverter.ToUInt16(directory, offset + 0x40);
                int type = directory[offset + 0x42];
                if (type == 0)
                {
                    continue;
                }

                int safeNameLength = Math.Max(0, Math.Min(nameLength, 64));
                string name = Encoding.Unicode.GetString(directory, offset, safeNameLength);
                name = name.TrimEnd('\0');

                long size = BitConverter.ToInt64(directory, offset + 0x78);
                if (size < 0)
                {
                    size = 0;
                }

                entries.Add(new DirectoryEntry
                {
                    Name = name,
                    Type = type,
                    StartSector = BitConverter.ToInt32(directory, offset + 0x74),
                    Size = size
                });
            }

            return entries;
        }

        private static byte[] TrimTo(byte[] data, long size)
        {
            if (size >= data.Length)
            {
                return data;
            }

            byte[] trimmed = new byte[size];
            Array.Copy(data, trimmed, (int)size);
            return trimmed;
        }

        private sealed class DirectoryEntry
        {
            public string Name { get; set; } = string.Empty;
            public int Type { get; set; }
            public int StartSector { get; set; }
            public long Size { get; set; }
        }
    }
}
