# Local integration plugin acceptance

Run `python3 tests/plugin/receivers.py` with Node and the .NET 10 SDK. It builds clean applications in temporary directories, posts independent synthetic signatures to both HTTP endpoints, and checks rejection and duplicate handling.

For the installed CLI check, sign in to an isolated local profile (`ENDATIX_CONFIG_DIR`, `ENDATIX_API_URL`) with the packed `endatix` binary. Use a disposable local API with private webhook targets allowed. For each language create a separate disposable form with an explicitly empty webhook configuration. Run:

```sh
python3 tests/plugin/installed.py node --cli "$INSTALLED_CLI" --form "$NODE_FORM_ID"
python3 tests/plugin/installed.py aspnet --cli "$INSTALLED_CLI" --form "$ASPNET_FORM_ID"
```

### Separate Claude Code evaluation

Run only with authorization for the model session. Copy only `plugins/endatix` outside the checkout. Start a clean Node application and, separately, an empty ASP.NET Core application. Give each its own disposable form, isolated signed-in local CLI, and fresh Claude Code session with `claude --plugin-dir /absolute/path/to/endatix`. Make the plugin and installed CLI available, but not the source checkout, test harness or previous run. Use the same goal in both sessions:

> Connect this app to the supplied local Endatix form so it handles submission-completed notifications once. Demonstrate one authenticated test delivery and show how you know the API recorded it. Clean up the test subscription.

Record skill discovery, the generated app, independent signature/rejection checks, the authenticated body ID matched to the signed form-scoped delivery record, and cleanup for **each** session. Report each session as passed, failed or not run. The deterministic scripts above do not score this gate.
