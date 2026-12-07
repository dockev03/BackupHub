import js from '@eslint/js'
import prettier from 'eslint-config-prettier'
import i18next from 'eslint-plugin-i18next'
import reactHooks from 'eslint-plugin-react-hooks'
import reactRefresh from 'eslint-plugin-react-refresh'
import { defineConfig, globalIgnores } from 'eslint/config'
import globals from 'globals'
import tseslint from 'typescript-eslint'

// Colors must come from design tokens (CSS variables), never from literals in components.
const hexColor = '/#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\\b/'

export default defineConfig([
  globalIgnores(['dist', 'coverage']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      js.configs.recommended,
      tseslint.configs.strictTypeChecked,
      tseslint.configs.stylisticTypeChecked,
      reactHooks.configs.flat.recommended,
      reactRefresh.configs.vite,
    ],
    languageOptions: {
      ecmaVersion: 2023,
      globals: globals.browser,
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
    rules: {
      '@typescript-eslint/no-explicit-any': 'error',
      '@typescript-eslint/consistent-type-imports': 'error',
      '@typescript-eslint/restrict-template-expressions': ['error', { allowNumber: true }],
    },
  },
  {
    // No visible text hard-coded in the UI: every string goes through i18n keys.
    files: ['src/**/*.tsx'],
    ignores: ['src/**/*.test.tsx', 'src/test/**'],
    plugins: { i18next },
    rules: {
      'i18next/no-literal-string': [
        'error',
        {
          mode: 'jsx-only',
          'jsx-attributes': { include: ['^(aria-label|aria-description|title|alt|placeholder|label)$'] },
        },
      ],
      'no-restricted-syntax': [
        'error',
        {
          selector: `Literal[value=${hexColor}]`,
          message: 'Use design tokens (CSS variables) instead of hex colors.',
        },
        {
          selector: `TemplateElement[value.raw=${hexColor}]`,
          message: 'Use design tokens (CSS variables) instead of hex colors.',
        },
      ],
    },
  },
  {
    files: ['src/components/ui/**/*.tsx'],
    // shadcn/ui files export variants next to components.
    rules: { 'react-refresh/only-export-components': 'off' },
  },
  prettier,
])
