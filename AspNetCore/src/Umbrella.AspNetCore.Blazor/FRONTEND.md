# Frontend toolchain

Install dependencies from the repository root with `npm ci`; the root owns the workspace lockfile. Run frontend commands from this directory after installation. The packages require Node.js 22.22.3+ on the 22.x line, 24.15.0+ on the 24.x line, or 26.0.0+, and npm 10+.

```sh
npm run typecheck
npm test
npm run build
npm run build-release
```

TypeScript 7.0.2 is installed as `typescript7` through an npm alias. The name avoids a conflict with the optional `@typescript/native` peer that `typescript-eslint` reserves for its experimental TypeScript 7.1 backend.

Use `npm run typecheck` to check the complete project, including frontend tests. The Gulp task resolves the TypeScript 7 compiler explicitly because a bare `tsc` can select TypeScript 6 after a clean install. Development, release and analysis builds run the same check before linting and bundling. A compiler error stops the build.

Webpack uses [native TypeScript support](https://webpack.js.org/configuration/experiments/#experimentstypescript) to strip types during bundling. The `erasableSyntaxOnly` setting makes the compiler flag unsupported syntax such as enums and constructor parameter properties. Use explicit fields and assignments in constructors. MSBuild compilation remains blocked so npm owns the JavaScript assets.

Type-aware ESLint still requires the TypeScript 6 compiler API. The `typescript` dependency aliases Microsoft's `@typescript/typescript6` compatibility package for linting. Keep both aliases until `typescript-eslint` can run on TypeScript 7 alone, following [Microsoft's guidance for running TypeScript 7 alongside API-based tools](https://devblogs.microsoft.com/typescript/announcing-typescript-7-0/#running-side-by-side-with-typescript-60).

The shared lint rules live in `Tools/src/Umbrella.ESLint.Config` and are linked by NPM workspaces. Edits take effect on the next lint/build run without publishing. Local overrides belong in this project's `eslint.config.js`. See the shared package README for external consumption and release instructions.

Root commands also support `npm run lint`, `npm run typecheck`, `npm test`, `npm run build`, and `npm run build-release`. CI uses Node 24.16.0 and NPM 11.13.0. Run the asset build before `dotnet build` or `dotnet pack`; MSBuild does not restore or compile NPM assets automatically.
