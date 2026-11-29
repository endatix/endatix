# Form tools

Inspect and validate a serialized SurveyJS definition without saving it.

```ts
import { read, applyPatch } from "@endatix/form-tools";

const [question] = read(definition, { kind: "detail", name: "start_date" });
const preview = applyPatch(definition, [
  { op: "add", path: `${question.pointer}/title`, value: "First working day" },
], { dry_run: true });
```

`outline` returns text (default budget: 12,000 characters). `query` searches names, localized titles and choice text. `detail` returns all matching declarations with their exact pointers and detached JSON. Resolve pointers again after changing the definition.

`references` returns matching declaration `targets`, direct inbound `edges`, and analysis `issues`. Each edge includes its source pointer, raw reference, role and resolved declaration pointer. This is a static analysis of standard serialized properties and parsed operands. It does not evaluate expressions. An empty list is not a guarantee that removal is safe: custom properties, runtime values, aggregate filters and ambiguous or malformed sites can prevent resolution. Check `issues`, preview the change and inspect its findings.

For carry-forward choices, a bare source name identifies a survey question; a `panel.` or `row.` prefix addresses a sibling in the current record. Explicit value and text selectors match stored keys exactly, including case. When a record source omits its value selector, the runtime uses the first key of each answer object. The lookup reports that dependency as dynamic alongside the known source question.

`applyPatch` returns either `invalid` (zero-based operation index and reason) or `preview` (detached candidate, change flag and lint report). Both ordinary and dry-run calls evaluate the whole patch without modifying the input. The caller decides whether to save the candidate. Lint suggestions are separate patches against that candidate; re-lint after choosing a fix.

`lint(candidate, baseline?)` keeps the standard findings and reports introduced errors and warnings, including repeated occurrences. Supply `baseline` in `applyPatch` options to compare a series of edits to the original version. `reviewWarnings` singles out newly empty pages and elements that can never become visible. The additional `expression/read-only` rule checks explicit `readOnly: true` on serialized expression questions: SurveyJS 3.2.5 does not load `runIfReadOnly` from JSON.
