namespace FoundryConnector.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.WriteLine("foundry-connector " + (args.Length == 0 ? "(no command yet)" : args[0]));
        return 0;
    }
}
