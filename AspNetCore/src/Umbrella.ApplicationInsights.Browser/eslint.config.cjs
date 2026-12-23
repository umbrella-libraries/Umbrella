const umbrella = require("@umbrella-libraries/eslint-config");

module.exports = umbrella({
	tsconfigRootDir: __dirname,
	files: ["src/**/*.ts"]
});
