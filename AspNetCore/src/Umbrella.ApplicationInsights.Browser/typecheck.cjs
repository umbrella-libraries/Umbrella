const path = require("node:path");
const { spawnSync } = require("node:child_process");

// ESLint uses the TypeScript 6 API. Run the same TypeScript 7 compiler as Umbrella.AspNetCore.Blazor.
const compiler = path.join(path.dirname(require.resolve("typescript7/package.json")), "bin", "tsc");
const result = spawnSync(process.execPath, [compiler, "--noEmit"], { stdio: "inherit", cwd: __dirname });
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
