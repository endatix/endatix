# Form tool catalogue

`@endatix/agent-tools` describes form operations and submission statistics for client developers. The local CLI and stdio server offer `preview_form_draft` for evaluating edits; they do not serve the catalogue's mutating `patch_form_draft` contract. From the workspace root, run `pnpm turbo run build test --filter=@endatix/agent-tools...`. The build writes MCP tool definitions to `dist/mcp.json`, CLI command and flag specifications to `dist/cli.json`, and Markdown pages to `dist/docs/`.

```ts
import { generateSurfaces, type ToolInput } from "@endatix/agent-tools";

const { mcp, cli, docs } = generateSurfaces();
const input: ToolInput<"get_form"> = {
  formId: "42",
  read: { kind: "outline" },
  response_format: "concise",
};
```

The catalogue describes contracts; callers implement them. Filter by effective scope and permission before listing tools, and reauthorize each call. Return structured results in either presentation format. For a failed MCP call, set `isError` and include the structured recovery result.

A patch preview never saves. Before a save, check the reviewed Version, resolve introduced errors, and surface review warnings. A saved or unchanged result requires an acknowledgement. A writer must support exact-request idempotency before offering apply; after a stale base, read the winning Version and review the patch again.

To exercise the generated definitions on a disposable local API, pipe its temporary bearer on stdin to `node packages/agent-tools/scripts/smoke.mjs <local-api-origin>` after building. The smoke creates one synthetic form, finds it, reads and lints its draft, previews an edit and reads the draft back to check it stayed unchanged.
