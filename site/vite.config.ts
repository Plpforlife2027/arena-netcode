/// <reference types="vitest/config" />
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  // Relative paths, so the built site works from any folder on any host.
  base: './',
  test: {
    environment: 'jsdom', // A browser-like page for the components to draw into.
    setupFiles: './src/test-setup.ts',
  },
})
