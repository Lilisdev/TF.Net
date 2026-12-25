using System;
using System.Runtime.Loader;
using FortRise;
using Microsoft.Extensions.Logging;

namespace TfNet.FortRiseMod.Tests;

/// <summary>Test only: another mod uses the library through its dependency on TF.Net.</summary>
public sealed class ConsumerMod : Mod
{
    public ConsumerMod(IModContent content, IModuleContext context, ILogger logger) : base(content, context, logger)
    {
        using var client = new TfNetClient(new TfNetClientOptions());
        bool shared = AssemblyLoadContext.GetLoadContext(client.GetType().Assembly) == AssemblyLoadContext.Default;
        Console.WriteLine($"[tfnet-consumer] {client.GetType().FullName} made, shared {shared}");
    }
}
