// Everything that runs in the WebView must parse as ES2019 and use only Chrome 79 APIs.
'use strict';
const globals = require('globals');
const compat = require('eslint-plugin-compat');

module.exports = [
  {
    // Every .js file except the ones that run in Node on the PC.
    files: ['**/*.js'],
    ignores: ['eslint.config.js', 'preview/serve.js', 'tools/check.js', 'tools/run-browser.js'],
    ...compat.configs['flat/recommended'],
    languageOptions: { ecmaVersion: 2019, sourceType: 'script', globals: globals.browser },
    rules: { 'compat/compat': 'error', 'no-undef': 'error', 'no-unused-vars': 'error' },
  },
];
