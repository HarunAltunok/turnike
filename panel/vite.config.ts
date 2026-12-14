import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Geliştirmede Edge (5080) ve bulut (5090) aynı kökten görünsün diye vekil.
// Edge içine gömülü derlemede (npm run build:edge) panel Edge'in kendi adresinden sunulur.
export default defineConfig({
  plugins: [react()],
  base: "./",
  server: {
    proxy: {
      "/edge-api": { target: "http://localhost:5080", rewrite: (p) => p.replace(/^\/edge-api/, "") },
      "/cloud-api": { target: "http://localhost:5090", ws: true, rewrite: (p) => p.replace(/^\/cloud-api/, "") },
    },
  },
});
