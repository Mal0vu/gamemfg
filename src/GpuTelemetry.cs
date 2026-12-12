using System;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AIVideoFrameGeneration
{
    internal sealed class GpuTelemetry : IDisposable
    {
        private bool initialized;
        private IntPtr device;

        public GpuTelemetry()
        {
            try { initialized = nvmlInit_v2() == 0; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // Readings come from the NVIDIA driver. Other cards have none.
        public void Select(uint vendorId, uint deviceId)
        {
            device = IntPtr.Zero;
            uint count;
            if (initialized && Driver.Length == 0)
            {
                var text = new byte[80];
                if (nvmlSystemGetDriverVersion(text, (uint)text.Length) == 0)
                    Driver = System.Text.Encoding.ASCII.GetString(text, 0, Array.IndexOf(text, (byte)0));
            }
            if (!initialized || vendorId != 0x10DE || nvmlDeviceGetCount_v2(out count) != 0) return;
            for (uint i = 0; i < count && device == IntPtr.Zero; i++)
            {
                IntPtr candidate;
                PciInfo pci;
                if (nvmlDeviceGetHandleByIndex_v2(i, out candidate) == 0 && nvmlDeviceGetPciInfo_v3(candidate, out pci) == 0 &&
                    pci.DeviceAndVendor == (deviceId << 16 | vendorId))
                    device = candidate;
            }
        }

        public bool Available { get { return device != IntPtr.Zero; } }
        public string Usage { get; private set; } = "—";
        public string Temperature { get; private set; } = "—";
        public string Memory { get; private set; } = "—";

        // The same readings as numbers. Null when the driver does not give one.
        public string Driver { get; private set; } = "";
        public uint? LoadPercent { get; private set; }
        public uint? TemperatureC { get; private set; }
        public uint? CoreClockMHz { get; private set; }
        public uint? MemoryClockMHz { get; private set; }
        public double? PowerWatts { get; private set; }
        public ulong? VramUsedMiB { get; private set; }

        public void Refresh()
        {
            Usage = Temperature = Memory = "—";
            LoadPercent = TemperatureC = CoreClockMHz = MemoryClockMHz = null;
            PowerWatts = null;
            VramUsedMiB = null;
            if (device == IntPtr.Zero) return;
            Utilization utilization;
            if (nvmlDeviceGetUtilizationRates(device, out utilization) == 0)
            {
                LoadPercent = utilization.Gpu;
                Usage = utilization.Gpu + "%";
            }
            uint degrees;
            if (nvmlDeviceGetTemperature(device, 0, out degrees) == 0)
            {
                TemperatureC = degrees;
                Temperature = degrees + " °C";
            }
            MemoryInfo memory;
            if (nvmlDeviceGetMemoryInfo(device, out memory) == 0)
            {
                VramUsedMiB = memory.Used / 1048576;
                Memory = String.Format("{0:N0} / {1:N0} MiB",
                    memory.Used / 1048576, memory.Total / 1048576);
            }
            uint value;
            if (nvmlDeviceGetClockInfo(device, 0, out value) == 0) CoreClockMHz = value;
            if (nvmlDeviceGetClockInfo(device, 2, out value) == 0) MemoryClockMHz = value;
            if (nvmlDeviceGetPowerUsage(device, out value) == 0) PowerWatts = value / 1000.0;
        }

        public void Dispose()
        {
            if (initialized) nvmlShutdown();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Utilization { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Explicit, Size = 68)]
        private struct PciInfo { [FieldOffset(28)] public uint DeviceAndVendor; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryInfo { public ulong Total, Free, Used; }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlShutdown();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlSystemGetDriverVersion(byte[] version, uint length);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint megahertz);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, out PciInfo info);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint degrees);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo memory);
    }
}
