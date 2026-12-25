using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace MagpieTalk
{
    internal interface IRecorder : IDisposable
    {
        int Peak { get; }
        void Start();
        void Poll();
        byte[] Finish();
    }

    internal sealed class Microphone : IRecorder
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct Format
        {
            internal ushort Tag, Channels;
            internal uint SamplesPerSecond, BytesPerSecond;
            internal ushort BlockAlign, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            internal IntPtr Data;
            internal uint Length, Recorded;
            internal IntPtr User;
            internal uint Flags, Loops;
            internal IntPtr Next, Reserved;
        }

        [DllImport("winmm.dll")]
        private static extern uint waveInOpen(out IntPtr handle, uint device, ref Format format, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")]
        private static extern uint waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);
        [DllImport("winmm.dll")]
        private static extern uint waveInAddBuffer(IntPtr handle, IntPtr header, uint size);
        [DllImport("winmm.dll")]
        private static extern uint waveInStart(IntPtr handle);
        [DllImport("winmm.dll")]
        private static extern uint waveInReset(IntPtr handle);
        [DllImport("winmm.dll")]
        private static extern uint waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
        [DllImport("winmm.dll")]
        private static extern uint waveInClose(IntPtr handle);

        private const int BlockSize = Wave.BytesPerSecond / 20;
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(Header));
        private readonly List<IntPtr> buffers = new List<IntPtr>();
        private readonly MemoryStream audio = new MemoryStream();
        private readonly byte[] block = new byte[BlockSize];
        private IntPtr device;
        private int next;
        public int Peak { get; private set; }

        private static void Check(uint status)
        {
            if (status != 0) throw new InvalidDataException("麦克风不可用（" + status + "），请检查默认输入设备和权限");
        }

        internal Microphone()
        {
            var format = new Format {
                Tag = 1, Channels = 1, SamplesPerSecond = Wave.Rate, BytesPerSecond = Wave.BytesPerSecond,
                BlockAlign = 2, Bits = 16
            };
            try
            {
                Check(waveInOpen(out device, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0));
                for (int index = 0; index < 24; index++)
                {
                    IntPtr pointer = Marshal.AllocHGlobal((int)HeaderSize + BlockSize);
                    var header = new Header { Data = IntPtr.Add(pointer, (int)HeaderSize), Length = BlockSize };
                    Marshal.StructureToPtr(header, pointer, false);
                    uint result = waveInPrepareHeader(device, pointer, HeaderSize);
                    if (result != 0) Marshal.FreeHGlobal(pointer);
                    Check(result);
                    buffers.Add(pointer);
                    Check(waveInAddBuffer(device, pointer, HeaderSize));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Start() { Check(waveInStart(device)); }

        private void Drain(bool recording)
        {
            for (int index = 0; index < buffers.Count; index++)
            {
                IntPtr pointer = buffers[next];
                var header = (Header)Marshal.PtrToStructure(pointer, typeof(Header));
                if ((header.Flags & 1) == 0) break;
                if (header.Recorded > BlockSize || header.Recorded % 2 != 0)
                    throw new InvalidDataException("录音格式异常，已取消");
                int count = Math.Min((int)header.Recorded, Wave.BytesPerSecond * Wave.RecordingSeconds - (int)audio.Length);
                if (count != 0)
                {
                    Marshal.Copy(header.Data, block, 0, count);
                    audio.Write(block, 0, count);
                    Peak = 0;
                    for (int offset = 0; offset < count; offset += 2)
                        Peak = Math.Max(Peak, Math.Abs((int)BitConverter.ToInt16(block, offset)));
                }
                if (recording)
                {
                    Marshal.WriteInt32(pointer, IntPtr.Size + sizeof(uint), 0);
                    Check(waveInAddBuffer(device, pointer, HeaderSize));
                }
                next = (next + 1) % buffers.Count;
            }
        }

        public void Poll() { Drain(true); }

        public byte[] Finish()
        {
            Check(waveInReset(device));
            Drain(false);
            return audio.ToArray();
        }

        public void Dispose()
        {
            if (device != IntPtr.Zero)
            {
                waveInReset(device);
                foreach (var pointer in buffers)
                {
                    if (waveInUnprepareHeader(device, pointer, HeaderSize) == 0) Marshal.FreeHGlobal(pointer);
                }
                buffers.Clear();
                waveInClose(device);
                device = IntPtr.Zero;
            }
            audio.Dispose();
        }
    }
}
