using System;
using SharpFuzz;
using TicTack;

internal static class Program
{
    private static void Main(string[] args)
    {
        Fuzzer.OutOfProcess.Run(input =>
        {
            var sep = input.IndexOf('\n');
            var pattern = sep >= 0 ? input[..sep] : input;
            var path = sep >= 0 ? input[(sep + 1)..] : input;

            var filter = new PatternFilter(new[] { pattern });
            _ = filter.ShouldProcess(path);
            _ = PathUtil.EnsureExtended(path);
        });
    }
}
