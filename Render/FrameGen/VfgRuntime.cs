using System.Runtime.InteropServices;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// NVIDIA's Video Effects runtime for VFG: four DLLs from NVIDIA's own "nvidia-vfx" package
/// (0.2.0.0, Video Effects SDK 1.3), shipped with Ripsaw in FrameGen\VFG with NVIDIA's license
/// texts.
/// </summary>
internal static class VfgRuntime
{
    /// <summary>In load order: CUDA runtime, image library, effects core, the effect itself.</summary>
    public static readonly string[] Files = { "cudart64_12.dll", "NVCVImage.dll", "NVVideoEffects.dll", "nvVFXVideoFrameGeneration.dll" };

    private static string Bundled => Path.Combine(FrameGenCatalog.ModelFolder, "VFG");

    /// <summary>The folder holding the runtime, or null when it is missing from the install.</summary>
    public static string? Folder => Files.All(f => File.Exists(Path.Combine(Bundled, f))) ? Bundled : null;

    private static int? _sm;

    /// <summary>
    /// The CUDA compute capability of the first NVIDIA GPU (89 for an RTX 40, 120 for an RTX 50),
    /// or 0 when it cannot be read. Needs the runtime.
    /// </summary>
    public static unsafe int ComputeCapability()
    {
        if (_sm is { } known) return known;
        int sm = 0;
        try
        {
            if (Folder is { } folder && NativeLibrary.TryLoad(Path.Combine(folder, Files[0]), out var cudart))
            {
                var count = (delegate* unmanaged<int*, int>)NativeLibrary.GetExport(cudart, "cudaGetDeviceCount");
                var attribute = (delegate* unmanaged<int*, int, int, int>)NativeLibrary.GetExport(cudart, "cudaDeviceGetAttribute");
                int n = 0, major = 0, minor = 0;
                // shortcut: reads CUDA device 0, which is the preview's card on single-GPU PCs; match by LUID if dual NVIDIA setups show up.
                if (count(&n) == 0 && n > 0 && attribute(&major, 75, 0) == 0 && attribute(&minor, 76, 0) == 0)
                    sm = major * 10 + minor;
            }
        }
        catch { sm = 0; }
        _sm = sm;
        return sm;
    }
}
