import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The browser always calls the API at the relative path /api (same origin).
// - `npm run dev`: Vite proxies /api to API_PROXY_TARGET (default http://127.0.0.1:8000).
// - production: serve the static build and route /api to the api service on the same host
//   (ingress / Gateway / reverse proxy), so no CORS and no per-environment builds.
// VITE_API_BASE_URL can still point at another origin at build time if really needed.
const apiTarget = process.env.API_PROXY_TARGET || 'http://127.0.0.1:8000';

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    host: '0.0.0.0',
    proxy: { '/api': { target: apiTarget, changeOrigin: true } },
  },
  preview: {
    port: 4173,
    proxy: { '/api': { target: apiTarget, changeOrigin: true } },
  },
  build: { outDir: 'dist', sourcemap: false },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/setupTests.js'],
    globals: true,
  },
});
