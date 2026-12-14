using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RigolWaveStream
{
    /// <summary>
    /// Minimal USBTMC transport for the Rigol DS1000E USB interface on Windows.
    /// It talks to the generic WinUSB driver installed for VID_1AB1 / PID_0588 and
    /// needs neither VISA nor the vendor driver. Only the small message sizes used
    /// by this application (IDN, metadata queries, 600-point waveforms) are needed.
    /// </summary>
    internal sealed class ScopeLink : IDisposable
    {
        private const ushort RigolVid = 0x1AB1;
        private const ushort RigolPid = 0x0588;

        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;

        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfDeviceInterface = 0x00000010;
        private const int ErrorNoMoreItems = 259;
        private const int UsbEndpointTypeBulk = 2;
        private const int UsbEndpointDirectionMask = 0x80;

        private const byte UsbTmcDevDepMsgOut = 1;
        private const byte UsbTmcRequestDevDepMsgIn = 2;
        private const byte UsbTmcDevDepMsgIn = 2;
        private const int UsbTmcHeaderSize = 12;
        private const int RequestTransferSize = 4096;
        private const int PipeTimeoutMs = 5000;
        private const int MaxResponseBytes = 16 * 1024 * 1024;

        private static readonly Guid UsbDeviceInterfaceGuid =
            new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        private IntPtr _deviceHandle = IntPtr.Zero;
        private IntPtr _winUsbHandle = IntPtr.Zero;
        private byte _bulkInPipe;
        private byte _bulkOutPipe;
        private byte _tag;

        public void Open()
        {
            string devicePath = FindDevicePath();
            if (devicePath == null)
            {
                throw new InvalidOperationException(
                    "No Rigol USBTMC device (VID_1AB1, PID_0588) was found on WinUSB. " +
                    "Bind the scope to WinUSB with Zadig first.");
            }

            IntPtr device = Native.CreateFile(devicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOverlapped,
                IntPtr.Zero);

            if (device == IntPtr.Zero || device == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateFile failed for " + devicePath);
            }

            IntPtr winUsb;
            if (!Native.WinUsb_Initialize(device, out winUsb))
            {
                int error = Marshal.GetLastWin32Error();
                Native.CloseHandle(device);
                throw new Win32Exception(error, "WinUsb_Initialize failed.");
            }

            _deviceHandle = device;
            _winUsbHandle = winUsb;

            try
            {
                DiscoverEndpoints();
                SetPipeTimeout(_bulkInPipe, PipeTimeoutMs);
                SetPipeTimeout(_bulkOutPipe, PipeTimeoutMs);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Write(string command)
        {
            WriteMessage(command);
        }

        public string QueryText(string command)
        {
            byte[] response = QueryMessage(command);
            return Encoding.ASCII.GetString(response).Trim('\0', '\r', '\n', ' ');
        }

        public byte[] QueryWaveform(int channel)
        {
            byte[] response = QueryMessage(":WAV:DATA? CHAN" + channel);
            return ExtractScpiBlock(response);
        }

        public void Dispose()
        {
            if (_winUsbHandle != IntPtr.Zero)
            {
                Native.WinUsb_Free(_winUsbHandle);
                _winUsbHandle = IntPtr.Zero;
            }
            if (_deviceHandle != IntPtr.Zero)
            {
                Native.CloseHandle(_deviceHandle);
                _deviceHandle = IntPtr.Zero;
            }
        }

        private byte[] QueryMessage(string command)
        {
            WriteMessage(command);

            byte tag = NextTag();
            byte[] request = BuildRequestIn(tag, RequestTransferSize);
            WritePipe(request);

            byte[] first = new byte[UsbTmcHeaderSize + RequestTransferSize];
            int received = ReadPipe(first);
            if (received < UsbTmcHeaderSize)
            {
                throw new IOException("USBTMC response is shorter than its 12-byte header.");
            }
            if (first[0] != UsbTmcDevDepMsgIn)
            {
                throw new IOException("Unexpected USBTMC response message id: " + first[0]);
            }

            uint total = BitConverter.ToUInt32(first, 4);
            if (total > MaxResponseBytes)
            {
                throw new IOException("USBTMC response is unexpectedly large: " + total + " bytes.");
            }

            int firstPayload = Math.Min((int)total, received - UsbTmcHeaderSize);
            byte[] data = new byte[(int)total];
            Buffer.BlockCopy(first, UsbTmcHeaderSize, data, 0, firstPayload);

            int done = firstPayload;
            while (done < data.Length)
            {
                int want = Math.Min(4096, data.Length - done);
                byte[] chunk = new byte[want];
                int got = ReadPipe(chunk);
                if (got <= 0)
                {
                    throw new IOException("USBTMC device stopped before the whole response was read.");
                }
                int copy = Math.Min(got, want);
                Buffer.BlockCopy(chunk, 0, data, done, copy);
                done += copy;
            }

            return data;
        }

        private void WriteMessage(string command)
        {
            byte[] payload = Encoding.ASCII.GetBytes(command + "\n");
            byte tag = NextTag();

            int paddedLength = (payload.Length + 3) & ~3;
            byte[] packet = new byte[UsbTmcHeaderSize + paddedLength];
            packet[0] = UsbTmcDevDepMsgOut;
            packet[1] = tag;
            packet[2] = (byte)~tag;
            packet[3] = 0;
            Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, packet, 4, 4);
            packet[8] = 0x01; // EOM
            Buffer.BlockCopy(payload, 0, packet, UsbTmcHeaderSize, payload.Length);
            WritePipe(packet);
        }

        private static byte[] BuildRequestIn(byte tag, uint transferSize)
        {
            byte[] packet = new byte[UsbTmcHeaderSize];
            packet[0] = UsbTmcRequestDevDepMsgIn;
            packet[1] = tag;
            packet[2] = (byte)~tag;
            packet[3] = 0;
            Buffer.BlockCopy(BitConverter.GetBytes(transferSize), 0, packet, 4, 4);
            packet[8] = 0x00; // no termchar
            return packet;
        }

        private void WritePipe(byte[] data)
        {
            int written;
            if (!Native.WinUsb_WritePipe(_winUsbHandle, _bulkOutPipe, data, data.Length,
                    out written, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WinUsb_WritePipe failed.");
            }
        }

        private int ReadPipe(byte[] data)
        {
            int read;
            if (!Native.WinUsb_ReadPipe(_winUsbHandle, _bulkInPipe, data, data.Length,
                    out read, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WinUsb_ReadPipe failed.");
            }
            return read;
        }

        private void DiscoverEndpoints()
        {
            UsbInterfaceDescriptor descriptor;
            if (!Native.WinUsb_QueryInterfaceSettings(_winUsbHandle, 0, out descriptor))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WinUsb_QueryInterfaceSettings failed.");
            }

            byte bulkIn = 0;
            byte bulkOut = 0;
            for (byte index = 0; index < descriptor.NumberOfEndpoints; index++)
            {
                WinUsbPipeInformation pipe;
                if (!Native.WinUsb_QueryPipe(_winUsbHandle, 0, index, out pipe))
                {
                    continue;
                }
                if (pipe.PipeType != UsbEndpointTypeBulk)
                {
                    continue;
                }

                bool isIn = (pipe.PipeId & UsbEndpointDirectionMask) != 0;
                if (isIn && bulkIn == 0)
                {
                    bulkIn = pipe.PipeId;
                }
                else if (!isIn && bulkOut == 0)
                {
                    bulkOut = pipe.PipeId;
                }
            }

            if (bulkIn == 0 || bulkOut == 0)
            {
                throw new InvalidOperationException("The Rigol USB interface has no bulk IN/OUT pair.");
            }

            _bulkInPipe = bulkIn;
            _bulkOutPipe = bulkOut;
        }

        private void SetPipeTimeout(byte pipeId, uint timeoutMs)
        {
            uint value = timeoutMs;
            Native.WinUsb_SetPipePolicy(_winUsbHandle, pipeId, 0x03 /* PIPE_TRANSFER_TIMEOUT */,
                sizeof(uint), ref value);
        }

        private byte NextTag()
        {
            _tag = unchecked((byte)(_tag + 1));
            if (_tag == 0)
            {
                _tag = 1;
            }
            return _tag;
        }

        private static byte[] ExtractScpiBlock(byte[] response)
        {
            if (response.Length < 2 || response[0] != (byte)'#')
            {
                throw new IOException("The waveform reply is not an IEEE-488.2 definite-length block.");
            }

            int digits = response[1] - (byte)'0';
            if (digits <= 0 || digits > 9 || response.Length < 2 + digits)
            {
                throw new IOException("Malformed IEEE-488.2 block header.");
            }

            int length = int.Parse(Encoding.ASCII.GetString(response, 2, digits),
                CultureInfo.InvariantCulture);
            int start = 2 + digits;
            if (length < 0 || response.Length < start + length)
            {
                throw new IOException("Waveform block is shorter than its declared length.");
            }

            byte[] data = new byte[length];
            Buffer.BlockCopy(response, start, data, 0, length);
            return data;
        }

        private static string FindDevicePath()
        {
            Guid interfaceGuid = UsbDeviceInterfaceGuid;
            IntPtr deviceInfoSet = Native.SetupDiGetClassDevs(
                ref interfaceGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetupDiGetClassDevs failed.");
            }

            try
            {
                for (uint index = 0; ; index++)
                {
                    DeviceInterfaceData interfaceData = new DeviceInterfaceData
                    {
                        Size = Marshal.SizeOf(typeof(DeviceInterfaceData))
                    };
                    if (!Native.SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref interfaceGuid,
                            index, ref interfaceData))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == ErrorNoMoreItems)
                        {
                            break;
                        }
                        throw new Win32Exception(error, "SetupDiEnumDeviceInterfaces failed.");
                    }

                    string path = ReadDevicePath(deviceInfoSet, ref interfaceData);
                    if (path == null)
                    {
                        continue;
                    }

                    string expectedVid = "vid_" + RigolVid.ToString("x4", CultureInfo.InvariantCulture);
                    string expectedPid = "pid_" + RigolPid.ToString("x4", CultureInfo.InvariantCulture);
                    if (path.IndexOf(expectedVid, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        path.IndexOf(expectedPid, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return path;
                    }
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            return null;
        }

        private static string ReadDevicePath(IntPtr deviceInfoSet, ref DeviceInterfaceData interfaceData)
        {
            int required;
            Native.SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, IntPtr.Zero, 0,
                out required, IntPtr.Zero);
            if (required <= 0)
            {
                return null;
            }

            IntPtr detail = Marshal.AllocHGlobal(required);
            try
            {
                // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA is 8 on x64 and 4 + WCHAR on x86.
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 4 + Marshal.SystemDefaultCharSize);
                int ignored;
                if (!Native.SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, detail,
                        (uint)required, out ignored, IntPtr.Zero))
                {
                    return null;
                }
                return Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
            }
            finally
            {
                Marshal.FreeHGlobal(detail);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInterfaceData
        {
            public int Size;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UsbInterfaceDescriptor
        {
            public byte Length;
            public byte DescriptorType;
            public byte InterfaceNumber;
            public byte AlternateSetting;
            public byte NumberOfEndpoints;
            public byte InterfaceClass;
            public byte InterfaceSubClass;
            public byte InterfaceProtocol;
            public byte InterfaceString;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinUsbPipeInformation
        {
            public int PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
        }

        private static class Native
        {
            [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            internal static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
                IntPtr parentWindow, uint flags);

            [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet,
                IntPtr deviceInfoData, ref Guid interfaceGuid, uint memberIndex,
                ref DeviceInterfaceData interfaceData);

            [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
                ref DeviceInterfaceData interfaceData, IntPtr detailData, uint detailDataSize,
                out int requiredSize, IntPtr deviceInfoData);

            [DllImport("setupapi.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            internal static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode,
                IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes,
                IntPtr templateFile);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool CloseHandle(IntPtr handle);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_Free(IntPtr interfaceHandle);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle,
                byte alternateSetting, out UsbInterfaceDescriptor descriptor);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateSetting,
                byte pipeIndex, out WinUsbPipeInformation pipeInformation);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId,
                byte[] buffer, int bufferLength, out int lengthTransferred, IntPtr overlapped);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId,
                byte[] buffer, int bufferLength, out int lengthTransferred, IntPtr overlapped);

            [DllImport("winusb.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId,
                uint policyType, uint valueLength, ref uint value);
        }
    }
}
