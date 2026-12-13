using System.Text;
using FrostySdk.IO;

namespace FsLocalizationPlugin
{
    public static class ReaderStringExtension
    {
        /// <summary>
        /// Reads a null terminated string that stores one byte per character.
        /// </summary>
        /// <remarks>
        /// Strings inside a localization chunk are not UTF-8: they are a sequence of bytes that are
        /// looked up in the character table of the chunk, so each byte has to be read as a single
        /// character. NativeReader.ReadNullTerminatedString decodes UTF-8 instead, which expands the
        /// bytes of such a string and makes the decoder read past the end of it.
        /// </remarks>
        public static string ReadNullTerminatedOneBytePerCharString(this NativeReader reader)
        {
            StringBuilder sb = new StringBuilder();

            byte b;
            while ((b = reader.ReadByte()) != 0)
            {
                sb.Append((char)b);
            }

            return sb.ToString();
        }
    }
}
