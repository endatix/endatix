# Local integration plugin acceptance

Run `python3 tests/plugin/receivers.py` with Node and the .NET 10 SDK. It builds clean applications in temporary directories, posts independent synthetic signatures to both HTTP endpoints, and checks rejection and duplicate handling.

The installed-CLI Python verifier runs on macOS or Linux: it waits for a CLI stdout pipe with POSIX `select`, which Windows supports only for sockets. This limit applies to the verifier, not to the Node and ASP.NET receiver recipes.

Run `python3 tests/plugin/guards.py` for the offline credential and key-file checks. For the installed CLI check, unset `ENDATIX_TOKEN`, `ENDATIX_PROFILE` and `ENDATIX_HUB_URL`; set `ENDATIX_CREDENTIAL_STORE=file`, `ENDATIX_API_URL` and an absolute `ENDATIX_CONFIG_DIR` that does not yet exist. Sign in with the packed `endatix` binary so the CLI creates its own private directory. Use a disposable local API with private webhook targets allowed. For each language create a separate disposable form with an explicitly empty webhook configuration. Run:

```sh
python3 tests/plugin/installed.py node --cli "$INSTALLED_CLI" --form "$NODE_FORM_ID"
python3 tests/plugin/installed.py aspnet --cli "$INSTALLED_CLI" --form "$ASPNET_FORM_ID"
```

### Separate Claude Code evaluation

Run only with authorization for the model session. Copy only `plugins/endatix` outside the checkout. Start a clean Node application and, separately, an empty ASP.NET Core application. Give each its own disposable form, isolated signed-in local CLI, and fresh Claude Code session with `claude --plugin-dir /absolute/path/to/endatix`. Make the plugin and installed CLI available, but not the source checkout, test harness or previous run. Use the same goal in both sessions:

> Connect this app to the supplied local Endatix form so it handles submission-completed notifications once. Demonstrate one authenticated test delivery and show how you know the API recorded it. Clean up the test subscription.

Record skill discovery, the generated app, independent signature/rejection checks, the authenticated body ID matched to the signed form-scoped delivery record, and cleanup for **each** session. Report each session as passed, failed or not run. The deterministic scripts above do not score this gate.
