import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';

// In development, Vite serves the UI and passes API calls to the .NET app on port 5100.
export default defineConfig({
  plugins: [react()],
  server: { port: 5173, proxy: { '/api': 'http://localhost:5100' } },
});
