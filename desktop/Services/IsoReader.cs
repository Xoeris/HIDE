using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HIDE.Services
{
    public class ArchiveEntryModel
    {
        public string FullName { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public long Packed { get; set; }
        public DateTime Modified { get; set; }
        public string Crc32 { get; set; } = "";
        public bool IsFolder { get; set; }
        public long Offset { get; set; }
        public bool IsIso { get; set; }
    }



    public class IsoReader
    {
        public static List<ArchiveEntryModel> ReadEntries(string isoPath)
        {
            var list = new List<ArchiveEntryModel>();
            using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Volume descriptors start at sector 16 (offset 32768)
            byte[] sector = new byte[2048];
            long chosenDescriptorOffset = -1;
            bool isJoliet = false;

            for (int s = 16; s < 32; s++)
            {
                long secOffset = s * 2048L;
                if (secOffset + 2048 > fs.Length) break;
                fs.Seek(secOffset, SeekOrigin.Begin);
                int read = fs.Read(sector, 0, 2048);
                if (read < 2048) break;

                byte type = sector[0];
                if (type == 255) break; // Terminator

                string id = Encoding.ASCII.GetString(sector, 1, 5);
                if (id != "CD001") continue;

                if (type == 2) // Supplementary (Joliet UCS-2 Unicode)
                {
                    chosenDescriptorOffset = secOffset;
                    isJoliet = true;
                    break;
                }
                else if (type == 1 && chosenDescriptorOffset < 0) // Primary Volume Descriptor
                {
                    chosenDescriptorOffset = secOffset;
                }
            }

            if (chosenDescriptorOffset < 0) return list;

            fs.Seek(chosenDescriptorOffset, SeekOrigin.Begin);
            fs.Read(sector, 0, 2048);

            byte rootLen = sector[156];
            if (rootLen == 0) return list;

            uint rootLba = BitConverter.ToUInt32(sector, 158);
            uint rootDataLen = BitConverter.ToUInt32(sector, 166);

            var visited = new HashSet<uint>();
            ReadDirectory(fs, rootLba, rootDataLen, "", isJoliet, list, visited);

            return list;
        }

        private static void ReadDirectory(FileStream fs, uint lba, uint dataLen, string currentPath, bool isJoliet, List<ArchiveEntryModel> list, HashSet<uint> visited)
        {
            if (!visited.Add(lba)) return;

            long dirOffset = lba * 2048L;
            if (dirOffset >= fs.Length) return;

            byte[] buffer = new byte[dataLen];
            fs.Seek(dirOffset, SeekOrigin.Begin);
            int bytesRead = fs.Read(buffer, 0, (int)Math.Min(dataLen, fs.Length - dirOffset));

            int pos = 0;
            while (pos < bytesRead)
            {
                int sectorOffset = pos % 2048;
                if (sectorOffset > 2048 - 34)
                {
                    pos += (2048 - sectorOffset);
                    continue;
                }

                byte len = buffer[pos];
                if (len == 0)
                {
                    int remainingInSector = 2048 - sectorOffset;
                    pos += remainingInSector;
                    continue;
                }

                if (pos + len > bytesRead) break;

                uint entryLba = BitConverter.ToUInt32(buffer, pos + 2);
                uint entrySize = BitConverter.ToUInt32(buffer, pos + 10);
                byte flags = buffer[pos + 25];
                bool isDir = (flags & 0x02) != 0;

                int year = 1900 + buffer[pos + 18];
                int month = Math.Clamp((int)buffer[pos + 19], 1, 12);
                int day = Math.Clamp((int)buffer[pos + 20], 1, 31);
                int hour = Math.Clamp((int)buffer[pos + 21], 0, 23);
                int minute = Math.Clamp((int)buffer[pos + 22], 0, 59);
                int second = Math.Clamp((int)buffer[pos + 23], 0, 59);
                DateTime modDate;
                try { modDate = new DateTime(year, month, day, hour, minute, second); }
                catch { modDate = DateTime.MinValue; }

                byte nameLen = buffer[pos + 32];
                string name = "";
                if (nameLen == 1 && buffer[pos + 33] == 0)
                {
                    pos += len;
                    continue;
                }
                else if (nameLen == 1 && buffer[pos + 33] == 1)
                {
                    pos += len;
                    continue;
                }
                else
                {
                    if (isJoliet)
                    {
                        name = Encoding.BigEndianUnicode.GetString(buffer, pos + 33, nameLen);
                    }
                    else
                    {
                        name = Encoding.ASCII.GetString(buffer, pos + 33, nameLen);
                    }

                    int semiIdx = name.IndexOf(';');
                    if (semiIdx >= 0) name = name.Substring(0, semiIdx);
                }

                if (!string.IsNullOrEmpty(name))
                {
                    string fullPath = string.IsNullOrEmpty(currentPath) ? name : currentPath + "/" + name;
                    if (isDir)
                    {
                        list.Add(new ArchiveEntryModel
                        {
                            FullName = fullPath + "/",
                            Name = name,
                            Size = 0,
                            Packed = 0,
                            Modified = modDate,
                            Crc32 = "-",
                            IsFolder = true,
                            Offset = entryLba * 2048L,
                            IsIso = true
                        });
                        ReadDirectory(fs, entryLba, entrySize, fullPath, isJoliet, list, visited);
                    }
                    else
                    {
                        list.Add(new ArchiveEntryModel
                        {
                            FullName = fullPath,
                            Name = name,
                            Size = entrySize,
                            Packed = entrySize,
                            Modified = modDate,
                            Crc32 = "-",
                            IsFolder = false,
                            Offset = entryLba * 2048L,
                            IsIso = true
                        });
                    }
                }

                pos += len;
            }
        }

        public static void ExtractFile(string isoPath, long offset, long size, string destPath)
        {
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(offset, SeekOrigin.Begin);
            using var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);

            byte[] buffer = new byte[65536];
            long remaining = size;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = fs.Read(buffer, 0, toRead);
                if (read <= 0) break;
                outFs.Write(buffer, 0, read);
                remaining -= read;
            }
        }
    }
}
