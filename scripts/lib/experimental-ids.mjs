// Experimental IDs (AGENTS.md, C# conventions): the table in AGENTS.md, EndatixExperimentalIds in
// Directory.Build.props and the [Experimental("ENDATIXnnnn")] attributes in C# must agree, and a branch
// other than main may only use an ID that main's table already holds under the same feature name.
// Two branches that each take "the next free ID" collide at merge, and the ID is public.

const ROW = /^\s*\|\s*`(ENDATIX\d{4})`\s*\|\s*([^|]*?)\s*\|/;
const NEXT_FREE = /Next free ID:\s*`(ENDATIX\d{4})`/;

/** Map of ID -> feature name, from AGENTS.md's table rows. */
export function parseTable(agentsMd) {
  const rows = new Map();
  for (const line of agentsMd.split('\n')) {
    const match = ROW.exec(line);
    if (match) rows.set(match[1], match[2]);
  }
  return rows;
}

/** The ID on AGENTS.md's "Next free ID" line, or null. */
export function parseNextFree(agentsMd) {
  return NEXT_FREE.exec(agentsMd)?.[1] ?? null;
}

/** Set of IDs in Directory.Build.props' EndatixExperimentalIds. */
export function parseProps(props) {
  const match = /<EndatixExperimentalIds>([^<]*)<\/EndatixExperimentalIds>/.exec(props);
  return new Set((match?.[1] ?? '').split(';').map((id) => id.trim()).filter(Boolean));
}

/** Set of IDs in [Experimental("ENDATIXnnnn")] attributes, from `git grep -o` output or C# text. */
export function parseUsed(text) {
  return new Set([...text.matchAll(/Experimental\("(ENDATIX\d{4})"/g)].map((m) => m[1]));
}

/**
 * Returns one message per problem; empty when the IDs agree.
 * mainTable is main's table, or null on main itself (a PR into main is where an ID is reserved).
 */
export function checkIds({ table, nextFree, props, used, mainTable }) {
  const errors = [];
  for (const id of props) {
    if (!table.has(id)) errors.push(`${id} is in EndatixExperimentalIds (Directory.Build.props) but has no row in AGENTS.md's Experimental table.`);
  }
  for (const id of table.keys()) {
    if (!props.has(id)) errors.push(`${id} has a row in AGENTS.md's Experimental table but is not in EndatixExperimentalIds (Directory.Build.props).`);
  }
  for (const id of used) {
    if (!table.has(id)) errors.push(`${id} is used in an [Experimental] attribute but has no row in AGENTS.md's Experimental table.`);
  }
  const highest = [...table.keys()].sort().at(-1);
  if (nextFree && highest && nextFree <= highest) {
    errors.push(`AGENTS.md says the next free ID is ${nextFree}, but the table already holds ${highest}.`);
  }
  if (mainTable) {
    for (const [id, feature] of table) {
      const onMain = mainTable.get(id);
      if (onMain === undefined) {
        errors.push(`${id} (${feature}) has no row on main. Reserve it on main first: a PR into main that adds its table row and its EndatixExperimentalIds entry.`);
      } else if (onMain !== feature) {
        errors.push(`${id} is "${feature}" here but "${onMain}" on main: main has taken it. Reserve the next free ID on main and renumber.`);
      }
    }
  }
  return errors;
}
