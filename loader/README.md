# Version loader

`VersionLoader.cs` is an unchanged snapshot of the workspace's shared
`main/sts2/tools/ModVersionLoader/VersionLoader.cs`, copied on 2026-11-14.
Build it against the minimum supported SDK (0.107.1). Its assembly name is
`MerchantBlacklist`; the implementation assembly is `MerchantBlacklist.Impl`.
Both assemblies use the manifest's release version.

The package's three version directories currently contain the same tested,
reflection-compatible implementation. Do not publish the root DLL alone.
The root initializer selects and loads one implementation, whose initializer
installs Harmony patches. The existing two-frame hook initializes settings and
Godot nodes after optional integrations have had an opportunity to load.

Run `test-package.ps1` for discovery, selection, metadata and failure cases,
then `test-loader.ps1` for real Godot initialization and callbacks on all
supported SDKs. ENet regression also loads this packaged entry point.
