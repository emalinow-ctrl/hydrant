using Hydrant.Interop;

namespace Hydrant.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--dump-abi")
        {
            foreach (var line in CfAbi.DumpAbiLayout())
            {
                Console.WriteLine(line);
            }
            return 0;
        }

        Console.WriteLine("hydrant 0.1.0 - NativeAOT .NET 11 Cloud Files API provider");
        Console.WriteLine("Usage: hydrant --dump-abi");
        return 0;
    }
}
