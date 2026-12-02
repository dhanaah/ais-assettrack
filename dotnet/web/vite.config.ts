// Built bundle goes into the server's wwwroot/app - the app server needs no Node.js. Developed by RYZ Systems
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
export default defineConfig({
  plugins: [react()],
  base: '/app/',
  build: { outDir: '../src/AssetTrack.Api/wwwroot/app', emptyOutDir: true, chunkSizeWarningLimit: 800 },
  server: { proxy: { '/api': 'http://localhost:8101', '/static': 'http://localhost:8101', '/brand': 'http://localhost:8101' } },
});
