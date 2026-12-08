namespace RipsawStudio.Render.FrameGen;

/// <summary>Which frame generation methods this PC can run, and builds the chosen one.</summary>
internal static class FrameGenCatalog
{
    private const uint VendorNvidia = 0x10DE;

    /// <summary>Where the runtimes and models ship: a FrameGen folder next to the program.</summary>
    public static string ModelFolder => Path.Combine(AppContext.BaseDirectory, "FrameGen");

    /// <summary>The highest multiplier each method offers.</summary>
    public static int MaxMultiplier(FrameGenMethod method) => method switch
    {
        FrameGenMethod.Rsfg or FrameGenMethod.Vfg => 8,
        _ => 2,
    };

    /// <summary>
    /// Output frames per real frame: the one asked for (<paramref name="wanted"/> 2 or more), or
    /// automatically as many as the screen can show (a 30 fps game on a 144 Hz screen gets 4X),
    /// at least 2X so recordings gain too. Never more than the method offers, and always even:
    /// the half-way frame then exists, so a recording capped at 60 fps gets exactly the frames it needs.
    /// </summary>
    public static int Multiplier(FrameGenMethod method, double sourceFps, double displayHz, int wanted = 0)
    {
        double hz = displayHz > 0 ? displayHz : 60;
        int fit = wanted >= 2 ? wanted : (int)Math.Floor(hz / Math.Max(1, sourceFps) + 0.05);
        return Math.Clamp(fit & ~1, 2, MaxMultiplier(method));
    }

    public static List<FrameGenAvailability> Check(Presenter? presenter)
    {
        uint vendor = presenter?.AdapterVendorId ?? 0;
        string noCard = "The preview's graphics card is not running.";
        var list = new List<FrameGenAvailability>
        {
            new(FrameGenMethod.Rsfg, presenter is not null, presenter is null ? noCard : ""),
        };

        // RTX 40 (Ada, 8.9) and newer: NVIDIA's runtime refuses older cards.
        bool runtime = VfgRuntime.Folder is not null;
        bool rtx40 = vendor == VendorNvidia && runtime && VfgRuntime.ComputeCapability() >= 89;
        list.Add(new(FrameGenMethod.Vfg, rtx40 && presenter is not null,
            presenter is null ? noCard
            : vendor == VendorNvidia && !runtime ? "NVIDIA's runtime is missing from the FrameGen folder. Reinstall Ripsaw Studio."
            : !rtx40 ? "Needs an NVIDIA RTX 40 or 50 graphics card."
            : ""));

        bool fsr = File.Exists(Path.Combine(ModelFolder, FsrGenerator.Library));
        list.Add(new(FrameGenMethod.Fsr3, fsr && presenter is not null,
            presenter is null ? noCard
            : !fsr ? "AMD's FSR library is missing from the FrameGen folder. Reinstall Ripsaw Studio."
            : ""));
        return list;
    }

    /// <summary>
    /// Builds the generator for <paramref name="method"/>, or RSFG when that method cannot start
    /// on this PC (frame generation never stays off because of the card). Slow: never on the
    /// render thread.
    /// </summary>
    public static IFrameGenerator Create(FrameGenMethod method, D3D12Bridge bridge, int width, int height, int multiplier)
    {
        try
        {
            switch (method)
            {
                case FrameGenMethod.Vfg: return new VfgGenerator(bridge, width, height, multiplier);
                case FrameGenMethod.Fsr3: return new FsrGenerator(bridge, ModelFolder, width, height, multiplier);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"{method} could not start, using RSFG: {ex.Message}");
        }
        return new RsfgGenerator(bridge, width, height, multiplier);
    }
}
