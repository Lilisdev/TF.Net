# fortrisemod

TF.Net as a [FortRise](https://github.com/Terria-K/FortRise) mod. It shares the two C# libraries with the mods that
depend on it and shows in MODS that they are loaded. It does nothing else.

FortRise gives each mod its own load context, so a mod cannot see another mod's DLLs. This one loads `TfNet.Peer` and
`TfNet.Client` once, in the default context, where every mod finds them.

- **Build:** `dotnet build fortrisemod -c Release -p:TowerFallRefs=DIR`, `DIR` holding your own `TowerFall.Patch.dll`,
  `FNA.dll` and `Microsoft.Extensions.Logging.Abstractions.dll`. No game file is in this repository, so CI does not build it.
- **Install:** copy `TF.Net.dll`, `meta.json` and `lib/` from `bin/Release/net10.0/` to `Mods/TF.Net/`.
- **Use it from a mod:** add `{ "name": "TF.Net", "version": "1.0.0" }` to the `dependencies` of its `meta.json`, reference the
  libraries when building, and do **not** ship them: a copy beside your mod would be loaded instead, with different types.

`tests/Consumer` is a mod that does exactly that, for tests only.
