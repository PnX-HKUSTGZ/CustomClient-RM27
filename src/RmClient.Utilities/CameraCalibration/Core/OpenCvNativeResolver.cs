using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace RmClient.CameraCalibration;

internal static class OpenCvNativeResolver
{
    private const string LibraryName = "OpenCvSharpExtern";

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Registers bundled Ubuntu 24.04 OpenCvSharpExtern native library before OpenCvSharp P/Invoke.")]
    internal static void Initialize()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Cv2).Assembly, static (name, _, _) =>
            {
                if (!string.Equals(name, LibraryName, StringComparison.Ordinal))
                {
                    return IntPtr.Zero;
                }
                var assemblyDir = Path.GetDirectoryName(typeof(OpenCvNativeResolver).Assembly.Location);
                if (!string.IsNullOrEmpty(assemblyDir))
                {
                    var besideAssembly = Path.Combine(assemblyDir, "libOpenCvSharpExtern.so");
                    if (File.Exists(besideAssembly) && NativeLibrary.TryLoad(besideAssembly, out var asmHandle))
                    {
                        return asmHandle;
                    }
                }
                var bundled = Path.Combine(AppContext.BaseDirectory, "libOpenCvSharpExtern.so");
                return File.Exists(bundled) && NativeLibrary.TryLoad(bundled, out var handle) ? handle : IntPtr.Zero;
            });
        }
        catch (InvalidOperationException)
        {
            // Another host or module already installed a resolver on OpenCvSharp.
        }
    }
}
