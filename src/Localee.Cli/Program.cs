using System;
using System.Threading;
using System.Threading.Tasks;

namespace Localee.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        return await CliApplication.RunAsync(args, Console.Out, Console.Error, ct: cts.Token).ConfigureAwait(false);
    }
}
