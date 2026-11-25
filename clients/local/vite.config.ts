import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";
import path from "node:path";

// The build goes straight into the client's wwwroot; the client serves it on 127.0.0.1:7788.
// In dev, Vite proxies the local API to a running client and presents the client's own origin,
// because the client refuses cross-origin writes.
const client = "http://127.0.0.1:7788";

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: { "@": path.resolve(import.meta.dirname, "./src") },
  },
  build: {
    outDir: path.resolve(import.meta.dirname, "../../src/Client/Coordboard.Client/wwwroot"),
    emptyOutDir: true,
  },
  server: {
    port: 5177,
    strictPort: true,
    proxy: {
      "/api/local": { target: client, changeOrigin: true, headers: { origin: client } },
      "/auth": { target: client, changeOrigin: true },
    },
  },
});
