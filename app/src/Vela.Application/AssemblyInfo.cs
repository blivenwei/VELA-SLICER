using System.Runtime.CompilerServices;
[assembly: InternalsVisibleTo("Vela.Tests")]
[assembly: InternalsVisibleTo("Vela.FullSaveContractTests")]
// Upload integration tests hand a validated stream to the real Moonraker transport without a native SDK.
[assembly: InternalsVisibleTo("Vela.Upload.IntegrationTests")]

// Independent no-window process harness exercises existing internal ownership checkpoints.
[assembly: InternalsVisibleTo("Vela.UiHostProbe")]

// Trusted Desktop adapter borrows an editor only through the manager ownership check.
[assembly: InternalsVisibleTo("Vela.Desktop")]

// Desktop UI tests load a complete project authority into the document (project parameter sidebar).
[assembly: InternalsVisibleTo("Vela.UiTests")]

// Device tests (Snapmaker account store) give macOS a test key instead of the key file (Security.UserSecretProtection.MacKeyForTests).
[assembly: InternalsVisibleTo("Vela.Device.Tests")]
