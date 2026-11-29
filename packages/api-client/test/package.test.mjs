import { test } from "node:test";

test("the built package can be imported by name", async () => {
  await import("@endatix/api-client");
});
