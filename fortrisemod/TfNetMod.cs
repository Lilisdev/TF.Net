using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using FortRise;
using Microsoft.Extensions.Logging;

namespace TfNet.FortRiseMod;

/// <summary>Shares the TF.Net libraries with the mods that depend on "TF.Net", and shows in MODS that they are there.
/// FortRise gives each mod its own load context, which looks in the mod's folder, then in the default context: the
/// libraries are loaded in the default one, once, so every mod gets the same types.</summary>
public sealed class TfNetMod : Mod
{
    static readonly string[] Libraries = ["TfNet.Peer", "TfNet.Client"];   // the second uses the first

    public TfNetMod(IModContent content, IModuleContext context, ILogger logger) : base(content, context, logger)
    {
        foreach (var name in Libraries)
        {
            using var file = content.Root.GetRelativePath($"lib/{name}.dll").Stream;
            using var copy = new MemoryStream();
            file.CopyTo(copy); copy.Position = 0;
            Assembly library = AssemblyLoadContext.Default.LoadFromStream(copy);
            logger.LogInformation("{name} {version} shared", name, library.GetName().Version);
        }
    }
}
