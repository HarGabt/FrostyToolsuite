using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FrostySdk.IO
{
    public class NativeWriter : BinaryWriter
    {
        public long Position { get => BaseStream.Position; set => BaseStream.Position = value; }
        public long Length => BaseStream.Length;

        // NativeReader reads strings as UTF-8, so they have to be written as UTF-8 as well; the ANSI
        // encoding of the system loses every character outside of its code page on the round trip
        public NativeWriter(Stream inStream, bool leaveOpen = false, bool wide = false)
            : base(inStream, (wide) ? Encoding.Unicode : Encoding.UTF8, leaveOpen)
        {
        }

        public void Write(Guid value, Endian endian)
        {
            if (endian == Endian.Big)
            {
                byte[] b = value.ToByteArray();
                Write(b[3]); Write(b[2]); Write(b[1]); Write(b[0]);
                Write(b[5]); Write(b[4]);
                Write(b[7]); Write(b[6]);
                for (int i = 0; i < 8; i++)
                    Write(b[8 + i]);
            }
            else
                Write(value);
        }

        public void Write(short value, Endian endian)
        {
            if (endian == Endian.Big)
                Write((short)((ushort)(((value & 0xFF) << 8) | ((value & 0xFF00) >> 8))));
            else
                Write(value);
        }

        public void Write(ushort value, Endian endian)
        {
            if (endian == Endian.Big)
                Write(((ushort)(((value & 0xFF) << 8) | ((value & 0xFF00) >> 8))));
            else
                Write(value);
        }

        public void Write(int value, Endian endian)
        {
            if (endian == Endian.Big)
                Write(((value & 0xFF) << 24) | ((value & 0xFF00) << 8) | ((value >> 8) & 0xFF00) | ((value >> 24) & 0xFF));
            else
                Write(value);
        }

        public void Write(uint value, Endian endian)
        {
            if (endian == Endian.Big)
                Write(((value & 0xFF) << 24) | ((value & 0xFF00) << 8) | ((value >> 8) & 0xFF00) | ((value >> 24) & 0xFF));
            else
                Write(value);
        }

        public void Write(long value, Endian endian)
        {
            if (endian == Endian.Big)
            {
                Write(((long)((value & 0xFF) << 56) | ((value & 0xFF00) << 40) | ((value & 0xFF0000) << 24) | ((value & 0xFF000000) << 8))
                    | ((long)((value >> 8) & 0xFF000000) | ((value >> 24) & 0xFF0000) | ((value >> 40) & 0xFF00) | ((value >> 56) & 0xFF)));
            }
            else
                Write(value);
        }

        public void Write(ulong value, Endian endian)
        {
            if (endian == Endian.Big)
            {
                Write(((ulong)((value & 0xFF) << 56) | ((value & 0xFF00) << 40) | ((value & 0xFF0000) << 24) | ((value & 0xFF000000) << 8))
                    | ((ulong)((value >> 8) & 0xFF000000) | ((value >> 24) & 0xFF0000) | ((value >> 40) & 0xFF00) | ((value >> 56) & 0xFF)));
            }
            else
                Write(value);
        }

        private void WriteString(string str)
        {
            for (int i = 0; i < str.Length; i++)
                Write(str[i]);
        }

        public void WriteNullTerminatedString(string str)
        {
            WriteString(str);
            Write((char)0x00);
        }

        public void WriteSizedString(string str)
        {
            Write7BitEncodedInt(str.Length);
            WriteString(str);
        }

        public void WriteSizedNullTerminatedString(string str)
        {
            Write7BitEncodedInt(str.Length);
            WriteNullTerminatedString(str);
        }

        public void WriteFixedSizedString(string str, int size)
        {
            WriteString(str);
            for (int i = 0; i < (size - str.Length); i++)
                Write((char)0x00);
        }

        // ebx text is read one byte per char, so chars up to 0xFF go back as that byte; typed chars above it go out as UTF-8 like the game's own text
        public static byte[] GetEbxStringBytes(string str)
        {
            if (string.IsNullOrEmpty(str))
                return new byte[0];

            List<byte> bytes = new List<byte>(str.Length);
            int i = 0;
            while (i < str.Length)
            {
                if (str[i] <= 0xFF)
                {
                    bytes.Add((byte)str[i++]);
                    continue;
                }

                int start = i;
                while (i < str.Length && str[i] > 0xFF)
                    i++;
                bytes.AddRange(Encoding.UTF8.GetBytes(str.Substring(start, i - start)));
            }
            return bytes.ToArray();
        }

        public static int GetEbxStringByteCount(string str)
        {
            if (string.IsNullOrEmpty(str))
                return 0;

            int count = 0;
            int i = 0;
            while (i < str.Length)
            {
                if (str[i] <= 0xFF)
                {
                    count++;
                    i++;
                    continue;
                }

                int start = i;
                while (i < str.Length && str[i] > 0xFF)
                    i++;
                count += Encoding.UTF8.GetByteCount(str.Substring(start, i - start));
            }
            return count;
        }

        public void WriteNullTerminatedEbxString(string str)
        {
            Write(GetEbxStringBytes(str));
            Write((byte)0x00);
        }

        public void WriteFixedSizedEbxString(string str, int size)
        {
            byte[] bytes = GetEbxStringBytes(str);
            int count = Math.Min(bytes.Length, size);
            Write(bytes, 0, count);
            for (int i = count; i < size; i++)
                Write((byte)0x00);
        }

        public new void Write7BitEncodedInt(int value)
        {
            uint v = (uint)value;
            while (v >= 0x80)
            {
                Write((byte)(v | 0x80));
                v >>= 7;
            }
            Write((byte)v);
        }

        public void Write7BitEncodedLong(long value)
        {
            ulong v = (ulong)value;
            while (v >= 0x80)
            {
                Write((byte)(v | 0x80));
                v >>= 7;
            }
            Write((byte)v);
        }

        public void Write(Guid value) => Write(value.ToByteArray(), 0, 16);

        public void Write(Sha1 value) => Write(value.ToByteArray(), 0, 20);

        public void WriteLine(string str)
        {
            WriteString(str);
            Write((char)0x0D);
            Write((char)0x0A);
        }

        public void WritePadding(byte alignment)
        {
            if (alignment == 0)
            {
                return;
            }

            while (Position % alignment != 0)
                Write((byte)0x00);
        }

        public byte[] ToByteArray() => BaseStream is MemoryStream stream ? stream.ToArray() : null;
    }
}
