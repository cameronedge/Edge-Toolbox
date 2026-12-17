using Toolbox.Core;

namespace Toolbox.App.Stubs;

/// <summary>
/// STUB for IKeyStore (real one: W2, Windows Credential Manager). Holds the key in memory only,
/// so it is "not set" again after a restart. Never writes the key anywhere.
/// </summary>
public sealed class StubKeyStore : IKeyStore
{
    private string? _key;
    public string? GetApiKey() => _key;
    public void SetApiKey(string key) => _key = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    public void ClearApiKey() => _key = null;
    public string KeySource { get; set; } = "company";
}
