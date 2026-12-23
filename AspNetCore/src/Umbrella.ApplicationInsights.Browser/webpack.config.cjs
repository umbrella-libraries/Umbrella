const path = require('node:path');
const fs = require('node:fs');
const { Compilation, sources } = require('webpack');

const noticesPlugin = {
    apply(compiler) {
        compiler.hooks.thisCompilation.tap('Notices', compilation => {
            compilation.hooks.processAssets.tap({ name: 'Notices', stage: Compilation.PROCESS_ASSETS_STAGE_ADDITIONAL }, () => {
                const notices = new Map();
                for (const module of compilation.modules) {
                    let dir = module.resourceResolveData?.descriptionFileRoot;
                    if (dir?.includes('@nevware21')) dir = dir.split(path.sep + 'dist' + path.sep)[0];
                    if (!dir || dir === __dirname || notices.has(dir)) continue;
                    const files = fs.readdirSync(dir).filter(file => /^(license|notice)(\.txt|\.md)?$/i.test(file));
                    // These Microsoft MIT modules omit the shared copyright and license text.
                    if (!files.length && /(applicationinsights-(cfgsync|osplugin)|dynamicproto)-js$/.test(dir))
                        files.push('../applicationinsights-web/LICENSE');
                    if (!files.length) throw Error('Missing license for ' + dir);
                    const { name, version } = JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8'));
                    notices.set(dir, [name + ' ' + version, ...files.map(file => fs.readFileSync(path.join(dir, file), 'utf8'))].join('\n'));
                }
                if (!notices.size) throw Error('No third-party licenses found');
                compilation.emitAsset('NOTICE.txt', new sources.RawSource([...notices.values()].sort().join('\n\n')));
            });
        });
    }
};

module.exports = (_, argv) =>
{
	const development = argv.mode === "development";
	const shared = {
		mode: development ? "development" : "production",
		cache: development ? { type: "filesystem", buildDependencies: { config: [__filename] } } : false,
		devtool: development ? "inline-cheap-module-source-map" : false,
		resolve: { extensions: [".js", ".ts", ".json"] },
		stats: "errors-warnings"
	};

	return [
		{
			...shared,
			name: "insights",
			experiments: { typescript: true },
			entry: { insights: "./src/insights.ts", early: "./src/early.ts" },
			output: { path: path.resolve(__dirname, "wwwroot/dist"), filename: "[name].js", clean: true },
			plugins: [noticesPlugin]
		},
		{
			...shared,
			name: "bridge",
			experiments: { typescript: true, outputModule: true },
			entry: "./src/bridge.ts",
			// The interop module loads independently of the SDK. Never clean wwwroot.
			output: { path: path.resolve(__dirname, "wwwroot"), filename: "bridge.js", library: { type: "module" } }
		}
	];
};
