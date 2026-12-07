namespace ImageReducer.Batch;

internal sealed record ImageInspection
{
    public string Format { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Animated { get; init; }
    public bool Alpha { get; init; }
    public int Bits { get; init; } = 8;
    public bool PngLosslessOnly { get; init; }
    public bool JpegReversibleOnly { get; init; }
    public bool Hdr { get; init; }
    public bool SourceOnly { get; init; }
    public bool Motion { get; init; }
    public bool Secondary { get; init; }
    public bool MetadataPresent { get; init; }
    public bool PrivacyClear { get; init; }
    public bool SourceEligible { get; init; } = true;
    public bool HeaderLimited { get; init; }
    public bool MandatoryResizeOnly { get; init; }
    public int Orientation { get; init; } = 1;
    public string[] Warnings { get; init; } = [];
}

internal sealed record Candidate
{
    public string Path { get; init; } = "";
    public string Format { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public string Kind { get; init; } = "";
    public bool Verified { get; init; }
    public bool MetadataLoss { get; init; }
    public bool SecondarySafe { get; init; }
    public bool PrivacyClear { get; init; }
    public string? Preview { get; init; }
    public long Bytes { get; init; }
    public bool IsLosslessConversion => Verified && Kind is ("reversible" or "restored" or "pixelLossless");
}

internal sealed record Decision(Candidate? Winner, string Reason);
internal static class Decisions
{
    internal static bool Fits(int w, int h, ProcessingProfile p) => w > 0 && h > 0 &&
        (p.Resolution == "keep" || ((p.WidthLimit is null || w <= p.WidthLimit) &&
        (p.HeightLimit is null || h <= p.HeightLimit) &&
        (p.MegapixelLimit is null || (long)w * h <= Math.Max(1, Math.Floor(p.MegapixelLimit.Value * 1_000_000)))));

    internal static (int Width, int Height) Target(ImageInspection i, ProcessingProfile p)
    {
        if (Fits(i.Width, i.Height, p)) return (i.Width, i.Height);
        var scale = Math.Min(1, Math.Min((p.WidthLimit ?? int.MaxValue) / (double)i.Width,
            (p.HeightLimit ?? int.MaxValue) / (double)i.Height));
        if (p.MegapixelLimit is double mp)
            scale = Math.Min(scale, Math.Sqrt(Math.Max(1, Math.Floor(mp * 1_000_000)) / ((long)i.Width * i.Height)));
        (int Width, int Height) Quantize(double factor) => (
            Math.Max(1, (int)Math.Round(i.Width * factor, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(i.Height * factor, MidpointRounding.AwayFromZero)));
        var best = Quantize(scale);
        if (!Fits(best.Width, best.Height, p))
        {
            double low = 0, high = scale;
            for (int n = 0; n < 52; n++)
            {
                double mid = (low + high) / 2;
                var next = Quantize(mid);
                if (Fits(next.Width, next.Height, p)) { best = next; low = mid; }
                else high = mid;
            }
        }
        return MeetsPixelReduction(i, best.Width, best.Height, p) ? best : (i.Width, i.Height);
    }

    private static bool MeetsPixelReduction(ImageInspection source, int width, int height, ProcessingProfile profile) =>
        profile.EffectiveMinimumPixelReduction is not int percent ||
        (decimal)width * height * 100 < (decimal)source.Width * source.Height * (100 - percent);

    internal static Candidate Original(string path, long size, ImageInspection i, string? preview = null) =>
        new() { Path = path, Format = i.Format, Width = i.Width, Height = i.Height, Kind = "original",
            Verified = i.SourceEligible, Bytes = size, PrivacyClear = i.PrivacyClear, SecondarySafe = true, Preview = preview };

    internal static Decision Select(ImageInspection source, long size, ProcessingProfile p, string mode, IEnumerable<Candidate> candidates)
    {
        string target = p.OutputFormat == "original" ? source.Format : p.OutputFormat;
        var eligible = new List<Candidate>();
        var reasons = new HashSet<string>();
        foreach (var c in candidates)
        {
            string? reason = Exclusion(c, source, p, mode, target);
            if (reason is null) eligible.Add(c);
            else reasons.Add(reason);
        }
        if (source.Format == "png")
        {
            var pngLossless = eligible.FirstOrDefault(c => c.Kind == "pixelLossless");
            if (eligible.RemoveAll(c => c.Kind == "fullLossy" && (pngLossless is null ||
                (decimal)c.Bytes * 100 >= (decimal)pngLossless.Bytes * p.PngLossyJxlPercent)) > 0)
                reasons.Add($"Lossy PNG output must be smaller than {p.PngLossyJxlPercent}% of a verified lossless JPEG XL.");
        }

        // Preserve the source representation on a tie, then prefer reversible over pixel-lossless.
        var full = eligible.Where(c => c.Kind is "original" or "reversible" or "restored" or "pixelLossless")
            .OrderBy(c => c.Bytes).ThenBy(c => c.Kind switch { "original" => 0, "reversible" => 1, "restored" => 1, _ => 2 }).FirstOrDefault();
        if (full == null && p.ForceFormat && target == "jpeg")
            full = eligible.FirstOrDefault(c => c.Kind == "fullLossy" && c.Format == "jpeg");
        var reduction = eligible.Where(c => c.Kind == "resized" || (c.Kind == "fullLossy" && c.Format == "jxl"))
            .OrderBy(c => c.Bytes).FirstOrDefault();
        if (reduction != null)
        {
            var mandatory = p.Resolution == "resize" && p.RequireLimits && !Fits(source.Width, source.Height, p);
            if (mandatory) return new(reduction, "The resized output meets the mandatory resolution limits.");
            bool fullLossyTie = reduction.Kind == "fullLossy" && full != null && full.Bytes <= reduction.Bytes;
            if (!fullLossyTie && Meets(reduction.Bytes, size, p.EffectiveOriginalSavings)
                && (full is null || p.EffectiveFullSavings is not double fullGoal || Meets(reduction.Bytes, full.Bytes, fullGoal)))
                return new(reduction, "The encoded output meets the active file-size savings thresholds.");
            reasons.Add("The encoded alternative falls short of the required savings.");
        }
        if (full != null)
        {
            string why = full.Kind switch {
                "original" => "The original is the preferred eligible full-resolution file.",
                "restored" => "Recovered the JPEG bitstream from the JPEG XL file.",
                "reversible" => "The full-resolution JPEG XL reconstructs the complete original JPEG.",
                "pixelLossless" => "The full-resolution output preserves the decoded pixels.",
                _ => "The required JPEG format permits full-resolution lossy encoding." };
            return new(full, string.Join(" ", new[] { why }.Concat(reasons)));
        }
        return new(null, reasons.Count > 0 ? string.Join(" ", reasons) : "No verified candidate satisfies the profile.");
    }

    internal static IEnumerable<Candidate> UnresizedAlternatives(ImageInspection source, ProcessingProfile profile, string mode,
        IEnumerable<Candidate> encoded, Candidate? winner)
    {
        string target = profile.OutputFormat == "original" ? source.Format : profile.OutputFormat;
        return encoded.Where(c => c != winner && c.Preview is not null &&
            c.Kind is ("reversible" or "restored" or "pixelLossless" or "fullLossy") &&
            Exclusion(c, source, profile, mode, target) is null).OrderBy(c => c.Bytes);
    }

    private static bool Meets(long bytes, long baseline, double percent) =>
        (decimal)bytes * 100 <= (decimal)baseline * (100 - (decimal)percent);

    private static string? Exclusion(Candidate c, ImageInspection s, ProcessingProfile p, string mode, string target)
    {
        if (!c.Verified || c.Bytes <= 0 || c.Width <= 0 || c.Height <= 0) return "Content verification did not pass.";
        if (c.Kind is not ("original" or "reversible" or "restored" or "pixelLossless" or "resized" or "fullLossy"))
            return "Unknown encoding route.";
        if (c.Kind == "original" ? (p.ForceFormat && c.Format != target) : (c.Format != target))
            return "The output format does not match the profile.";
        if (p.Privacy != "none" && !c.PrivacyClear) return "Requested metadata removal could not be verified.";
        if (p.RequireLimits && !Fits(c.Width, c.Height, p)) return "The file exceeds a mandatory resolution limit.";
        if (s.Animated && c.Kind != "original") return "Animated images must remain unchanged.";
        if (s.JpegReversibleOnly && c.Kind is not ("original" or "reversible"))
            return "The extra byte in the JPEG header requires byte-for-byte reconstruction.";
        if (s.Format is "heif" or "avif" && c.Kind != "original" &&
            (s.SourceOnly || s.Hdr || target == "jpeg" && (s.Alpha || s.Bits > 8)))
            return "The selected output cannot preserve the HEIF/AVIF pixel representation.";
        if (s.Format == "png" && c.Kind != "original" && (target != "jxl" || s.PngLosslessOnly && c.Kind != "pixelLossless"))
            return "The PNG requires an unchanged or eligible full-resolution lossless output.";
        if (s.Motion && c.Kind != "original" && !(p.ArchiveMotion && c.Kind == "reversible" && c.SecondarySafe)
            && !(s.Format == "jxl" && c.Kind == "restored" && c.SecondarySafe))
            return "Motion Photo playback or complete JPEG reconstruction is required.";
        if (s.Secondary && !c.SecondarySafe) return "Preservation of embedded secondary media was not verified.";
        if (c.Width > s.Width || c.Height > s.Height) return "Upscaling is disabled.";
        if (c.Kind == "resized" && (p.Resolution != "resize" || Fits(s.Width, s.Height, p) || !Fits(c.Width, c.Height, p)))
            return "The resized candidate does not satisfy the selected limits.";
        if (c.Kind == "resized" && !MeetsPixelReduction(s, c.Width, c.Height, p))
            return "The resized candidate does not meet the minimum pixel count reduction.";
        if (c.Kind != "resized" && (c.Width != s.Width || c.Height != s.Height)) return "The full-resolution dimensions changed.";
        if (c.Kind == "fullLossy" && !(target == "jpeg" && p.ForceFormat) &&
            !(s.Format == "png" ? p.CanCompareLossyPng(s) : p.AllowLossyFullJxl && p.CanEncodeLossyFullResolutionJxl(s.Format)))
            return "Lossy encoding at original resolution was not authorized.";
        if (c.MetadataLoss && p.PreserveMetadata && p.MetadataLoss == "protect" && mode == "inplace")
            return "The replacement could lose protected metadata.";
        return null;
    }
}
