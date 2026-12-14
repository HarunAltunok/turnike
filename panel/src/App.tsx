// Aynı panel hem Edge'de (yerel, internetsiz) hem bulutta sunulur; hangisinde çalıştığını /health/live'dan öğrenir.
// Geliştirmede (npm run dev) iki ucu da vekil üzerinden gösterir ve aralarında geçiş sağlar.
import { useEffect, useState } from "react";
import { EdgeApp } from "./edge/EdgeApp";
import { CloudApp } from "./cloud/CloudApp";

type Mode = "edge" | "cloud";

const DEV_BASE: Record<Mode, string> = { edge: "/edge-api", cloud: "/cloud-api" };

export function App() {
  const [mode, setMode] = useState<Mode | null>(() =>
    import.meta.env.DEV ? ((localStorage.getItem("mode") as Mode) ?? "edge") : null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (import.meta.env.DEV) return;
    fetch("health/live", { cache: "no-store" })
      .then((r) => r.json() as Promise<{ component?: string }>)
      .then((j) => setMode(j.component === "cloud" ? "cloud" : "edge"))
      .catch(() => setError("Sunucuya ulaşılamadı."));
  }, []);

  const base = import.meta.env.DEV ? DEV_BASE[mode ?? "edge"] : "";
  const choose = (m: Mode) => { localStorage.setItem("mode", m); setMode(m); };

  return (
    <div className="page">
      <header>
        <div>
          <h1>Turnike · {mode === "cloud" ? "Bulut paneli" : "Geçiş paneli"}</h1>
          <div className="muted">
            {mode === "cloud" ? "Bulut: sahadan gelen son bilinen görünüm ve yönetim" : "Yerel Edge: internet olmadan çalışır"}
          </div>
        </div>
        {import.meta.env.DEV && (
          <div className="seg" role="tablist">
            <button className={mode === "edge" ? "on" : ""} onClick={() => choose("edge")}>Yerel Edge</button>
            <button className={mode === "cloud" ? "on" : ""} onClick={() => choose("cloud")}>Bulut</button>
          </div>
        )}
      </header>
      {error && <div className="freshness bad">{error}</div>}
      {mode === "edge" && <EdgeApp key="edge" base={base} />}
      {mode === "cloud" && <CloudApp key="cloud" base={base} />}
    </div>
  );
}
