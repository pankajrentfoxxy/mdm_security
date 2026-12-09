import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Dev: the API runs on :5080; same-origin proxy avoids CORS in development.
export default defineConfig({
  plugins: [react()],
  server: { port: 5173, proxy: { '/v1': 'http://localhost:5080' } },
});
