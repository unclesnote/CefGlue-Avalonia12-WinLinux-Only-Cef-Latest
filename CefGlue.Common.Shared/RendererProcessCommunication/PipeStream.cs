using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.Shared.RendererProcessCommunication
{
    internal sealed class PipeStream(Stream stream)
    {
        public async Task<string> ReadStringAsync(CancellationToken token)
        {
            var header = new byte[sizeof(int)];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            var length = BitConverter.ToInt32(header);
            if (length is < 0 or > 4 * 1024 * 1024 || length % 2 != 0)
                throw new InvalidDataException("Invalid crash report length.");

            var buffer = new byte[length];
            await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
            return Encoding.Unicode.GetString(buffer);
        }

        public void WriteString(string message)
        {
            var buffer = Encoding.Unicode.GetBytes(message);
            stream.Write(BitConverter.GetBytes(buffer.Length));
            stream.Write(buffer);
            stream.Flush();
        }
    }
}
