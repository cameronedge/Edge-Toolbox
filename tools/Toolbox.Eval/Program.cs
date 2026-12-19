using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Eval;

// Dry run by default: no API calls. The live client is built only after "--live" and a "y" on the console.
return await EvalCli.RunAsync(args, Console.In, Console.Out, CreateLiveClient);

static IClaudeClient? CreateLiveClient()
{
    // The key comes from Windows Credential Manager at run time and is never printed or written anywhere.
    var keys = new CredentialKeyStore(new JsonSettingsStore());
    var key = keys.GetApiKey();
    if (string.IsNullOrWhiteSpace(key)) return null;
    // No bigger-answer retry after a cut-off answer: each call costs at most one attempt's upper bound.
    return new ClaudeClient(() => key, new ClaudeModelCatalog(), new ClaudeClientOptions { MaxTokensRetryCap = 1 });
}
