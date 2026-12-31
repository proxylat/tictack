using System;
using TicTack;

namespace Corpus
{
    internal static class CompressArgs
    {
        internal static WimCompression? Parse(string? value) => value?.ToLowerInvariant() switch
        {
            "none" => WimCompression.None,
            "fast" => WimCompression.Fast,
            "max" or "maximum" => WimCompression.Max,
            "recovery" => WimCompression.Recovery,
            _ => null,
        };

        private static readonly string[] BackendArgs = ["none", "fast", "max", "recovery"];

        internal static string ToBackendArg(WimCompression compress, bool wimlib)
        {
            if (wimlib && compress == WimCompression.Max)
                return "maximum";
            var idx = (int)compress;
            if ((uint)idx >= (uint)BackendArgs.Length)
                throw new ArgumentOutOfRangeException(nameof(compress), compress, null);
            return BackendArgs[idx];
        }

        internal static string ToDismArg(WimCompression compress) => ToBackendArg(compress, wimlib: false);

        internal static string ToWimlibArg(WimCompression compress) => ToBackendArg(compress, wimlib: true);

        internal static int? ResolveSidecarZstdLevel(string? flag, bool zstd, int cfgLevel, out string? error)
        {
            error = null;
            if (string.IsNullOrEmpty(flag))
                return zstd ? cfgLevel : null;
            if (flag.StartsWith("--", StringComparison.Ordinal))
            {
                error = "bare --compress refuses (missing none|fast|max, got flag: " + flag + ")";
                return null;
            }
            var parsed = Parse(flag);
            if (parsed == null)
            {
                error = "invalid --compress (want none|fast|max, got: " + flag + ")";
                return null;
            }
            if (parsed == WimCompression.Recovery)
            {
                error = "--compress recovery is only valid for WIM/ESD (use none|fast|max)";
                return null;
            }
            if (parsed == WimCompression.None)
            {
                if (zstd)
                    error = "--compress none cannot combine with --zstd";
                return null;
            }
            return parsed == WimCompression.Fast ? 1 : 9;
        }

        internal static bool TryParseWimOrEsd(bool isWim, string? flag, ILogger log, out WimCompression compress)
        {
            compress = isWim ? WimCompression.Max : WimCompression.Recovery;
            if (string.IsNullOrEmpty(flag))
                return true;
            var parsed = flag.StartsWith("--", StringComparison.Ordinal) ? null : Parse(flag);
            if (parsed == null)
            {
                log.Error((isWim ? "invalid --compress (want none|fast|max, got: " : "invalid --compress (want recovery, got: ") + flag + ")");
                return false;
            }
            if (isWim && parsed == WimCompression.Recovery)
            {
                log.Error("--compress recovery is only valid for --to-esd / --convert (use none|fast|max for --to-wim)");
                return false;
            }
            if (!isWim && parsed != WimCompression.Recovery)
            {
                log.Error("--to-esd is always solid/recovery-compressed (use --compress recovery)");
                return false;
            }
            compress = parsed.Value;
            return true;
        }

        internal static bool TryParseOptional(string? flag, ILogger log, out WimCompression? compress)
        {
            compress = null;
            if (string.IsNullOrEmpty(flag))
                return true;
            var parsed = flag.StartsWith("--", StringComparison.Ordinal) ? null : Parse(flag);
            if (parsed == null)
            {
                log.Error("invalid --compress (want none|fast|max|recovery, got: " + flag + ")");
                return false;
            }
            compress = parsed;
            return true;
        }
    }
}
