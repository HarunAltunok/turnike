import { useEffect, useRef, useState } from "react";
import type { CloudSummary, DecisionCount, EdgeStatus } from "./types";
import { ago, outcomeLabel, reasonLabel, time } from "./labels";

type Source = "edge" | "cloud";

const EDGE_BASE = import.meta.env.DEV ? "/edge-api" : "";
const POLL_MS = 2000;

/** Belirli aralıkla veri çeker. Hata olunca son başarılı veri korunur ve eskidiği gösterilir. */
function usePoll<T>(url: string | null, headers: Record<string, string>) {
  const [data, setData] = useState<T | null>(null);
  const [okAt, setOkAt] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const headerKey = JSON.stringify(headers);
  const headersRef = useRef(headers);
  headersRef.current = headers;

  useEffect(() => {
    setData(null);
    setOkAt(null);
    setError(null);
    if (!url) return;
    let stopped = false;
    const tick = async () => {
      try {
        const r = await fetch(url, { headers: headersRef.current, cache: "no-store" });
        if (!r.ok) throw new Error(`${r.status} ${r.statusText}`);
        const json = (await r.json()) as T;
        if (!stopped) {
          setData(json);
          setOkAt(Date.now());
          setError(null);
        }
      } catch (e) {
        if (!stopped) setError(e instanceof Error ? e.message : String(e));
      }
    };
    void tick();
    const id = setInterval(tick, POLL_MS);
    return () => {
      stopped = true;
      clearInterval(id);
    };
  }, [url, headerKey]);

  return { data, okAt, error };
}

function useNow() {
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, []);
  return now;
}

function stored(key: string, fallback: string): [string, (v: string) => void] {
  const [v, setV] = useState(() => localStorage.getItem(key) ?? fallback);
  return [v, (nv: string) => { localStorage.setItem(key, nv); setV(nv); }];
}

export function App() {
  const [source, setSource] = useState<Source>(() => (localStorage.getItem("source") as Source) ?? "edge");
  const [cloudUrl, setCloudUrl] = stored("cloudUrl", import.meta.env.DEV ? "/cloud-api" : "http://localhost:5090");
  const [cloudKey, setCloudKey] = stored("cloudKey", "");
  const [exhibition, setExhibition] = stored("exhibition", "expo-dev");
  const now = useNow();

  const edge = usePoll<EdgeStatus>(source === "edge" ? `${EDGE_BASE}/api/status` : null, {});
  const cloud = usePoll<CloudSummary>(
    source === "cloud" && exhibition ? `${cloudUrl.replace(/\/$/, "")}/api/exhibitions/${encodeURIComponent(exhibition)}/summary` : null,
    { "X-Admin-Key": cloudKey },
  );
  const active = source === "edge" ? edge : cloud;
  const stale = active.okAt !== null && now - active.okAt > POLL_MS * 3;

  const choose = (s: Source) => { localStorage.setItem("source", s); setSource(s); };

  return (
    <div className="page">
      <header>
        <div>
          <h1>Geçiş paneli</h1>
          <div className="muted">
            {source === "edge" ? "Yerel Edge: internet olmadan çalışır" : "Bulut: sahadan gelen son bilinen görünüm"}
          </div>
        </div>
        <div className="seg" role="tablist">
          <button className={source === "edge" ? "on" : ""} onClick={() => choose("edge")}>Yerel Edge</button>
          <button className={source === "cloud" ? "on" : ""} onClick={() => choose("cloud")}>Bulut</button>
        </div>
      </header>

      {source === "cloud" && (
        <div className="settings">
          <label>Bulut adresi <input value={cloudUrl} onChange={(e) => setCloudUrl(e.target.value)} /></label>
          <label>Etkinlik <input value={exhibition} onChange={(e) => setExhibition(e.target.value)} /></label>
          <label>Yönetici anahtarı <input type="password" value={cloudKey} onChange={(e) => setCloudKey(e.target.value)} /></label>
        </div>
      )}

      <div className={`freshness ${active.error || stale ? "bad" : "good"}`}>
        {active.okAt === null && !active.error && "Bağlanıyor…"}
        {active.okAt === null && active.error && `Veri alınamadı: ${active.error}`}
        {active.okAt !== null && !active.error && !stale && `Canlı · ${ago(new Date(active.okAt).toISOString(), now)} güncellendi`}
        {active.okAt !== null && (active.error || stale) &&
          `ESKİ VERİ · son başarılı okuma ${time(new Date(active.okAt).toISOString())}${active.error ? ` · hata: ${active.error}` : ""}`}
      </div>

      {source === "edge" && edge.data && <EdgeView s={edge.data} now={now} />}
      {source === "cloud" && cloud.data && <CloudView s={cloud.data} now={now} />}
    </div>
  );
}

function Tile({ label, value, sub, tone }: { label: string; value: number | string; sub?: string; tone?: "warn" | "bad" }) {
  return (
    <div className={`tile ${tone ?? ""}`}>
      <div className="tile-label">{label}</div>
      <div className="tile-value">{typeof value === "number" ? value.toLocaleString("tr-TR") : value}</div>
      {sub && <div className="tile-sub">{sub}</div>}
    </div>
  );
}

function Counts(p: {
  verifiedEntries: number; estimatedEntries: number; verifiedExits: number; estimatedExits: number;
  uniqueTicketsEntered: number; insideVerified: number; insideEstimated: number; uncertain: number; pending: number;
}) {
  return (
    <section>
      <h2>Geçişler</h2>
      <p className="note">
        Doğrulanmış sayılar sensörden, tahmini sayılar sensörsüz hatlardaki izinlerden gelir ve asla toplanmaz.
        İçeride sayısı bilet bazlıdır; kimliksiz çıkışlar varsa kesin kişi sayısı değildir.
      </p>
      <div className="tiles">
        <Tile label="Giriş · doğrulanmış" value={p.verifiedEntries} />
        <Tile label="Giriş · tahmini" value={p.estimatedEntries} />
        <Tile label="Çıkış · doğrulanmış" value={p.verifiedExits} />
        <Tile label="Çıkış · tahmini" value={p.estimatedExits} />
        <Tile label="Tekil bilet (en az bir giriş)" value={p.uniqueTicketsEntered} />
        <Tile label="İçeride · doğrulanmış" value={p.insideVerified} />
        <Tile label="İçeride · tahmini" value={p.insideEstimated} />
        <Tile label="Bekleyen izin" value={p.pending} />
        <Tile label="Belirsiz (görevli)" value={p.uncertain} tone={p.uncertain > 0 ? "warn" : undefined} />
      </div>
    </section>
  );
}

function Decisions({ rows }: { rows: DecisionCount[] }) {
  const total = rows.reduce((a, r) => a + r.count, 0);
  return (
    <section>
      <h2>Kararlar ({total.toLocaleString("tr-TR")})</h2>
      <table>
        <thead><tr><th>Sonuç</th><th>Gerekçe</th><th className="num">Adet</th></tr></thead>
        <tbody>
          {rows.length === 0 && <tr><td colSpan={3} className="muted">Henüz karar yok</td></tr>}
          {[...rows].sort((a, b) => b.count - a.count).map((r) => (
            <tr key={r.outcome + r.reason}>
              <td><span className={`pill ${r.outcome}`}>{outcomeLabel[r.outcome] ?? r.outcome}</span></td>
              <td>{reasonLabel[r.reason] ?? r.reason}</td>
              <td className="num">{r.count.toLocaleString("tr-TR")}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  );
}

function EdgeView({ s, now }: { s: EdgeStatus; now: number }) {
  return (
    <>
      <div className={`banner ${s.ready ? "ok" : "down"}`}>
        <strong>{s.ready ? "Girişe hazır" : "Girişe hazır değil · çıkışlar serbest"}</strong>
        <span>{s.edgeId} · {s.exhibitionId} · liste sürümü {s.listVersion} · {s.ticketCount.toLocaleString("tr-TR")} bilet ({s.kioskTicketCount} kiosk)</span>
        {!s.ready && <ul>{s.notReadyReasons.map((r) => <li key={r}>{r}</li>)}</ul>}
        {!s.clockTrusted && <div>Saat güvenilmez: girişler görevliye yönlendiriliyor.</div>}
        {!s.storageHealthy && <div>Depolama yazılamıyor: yeni giriş izni verilmiyor.</div>}
      </div>

      <Counts {...s.passages} />

      <div className="cols">
        <Decisions rows={s.decisions} />
        <section>
          <h2>Bulut eşitlemesi</h2>
          {!s.sync?.cloudConfigured && <p className="muted">Bulut yapılandırılmamış (tek başına çalışma).</p>}
          {s.sync?.cloudConfigured && (
            <dl>
              <dt>Gönderilmeyi bekleyen olay</dt><dd className={s.outbox.pending > 0 ? "warn" : ""}>{s.outbox.pending.toLocaleString("tr-TR")}</dd>
              <dt>Çakışma (inceleme)</dt><dd className={s.outbox.conflict > 0 ? "bad" : ""}>{s.outbox.conflict}</dd>
              <dt>Son liste çekme</dt><dd>{ago(s.sync.lastPullOk, now)}</dd>
              <dt>Son olay gönderme</dt><dd>{ago(s.sync.lastPushOk, now)}</dd>
              <dt>Son hata</dt><dd className={s.sync.lastError ? "bad" : ""}>{s.sync.lastError ?? "yok"}</dd>
            </dl>
          )}
          <h2>Edge yanıt süresi</h2>
          <p className="muted">İsteğin gelişi → kalıcı karar. Okuyucu ve mekanik süre hariç.</p>
          <dl>
            <dt>p50 / p95 / p99</dt><dd>{s.latency.p50Ms} / {s.latency.p95Ms} / {s.latency.p99Ms} ms</dd>
            <dt>Örnek</dt><dd>{s.latency.count.toLocaleString("tr-TR")}</dd>
          </dl>
        </section>
      </div>

      <div className="cols">
        <section>
          <h2>Hatlar</h2>
          <table>
            <thead><tr><th>Hat</th><th>Yön</th><th>Grup</th><th>Sensör</th></tr></thead>
            <tbody>
              {s.lanes.map((l) => (
                <tr key={l.laneId}>
                  <td><strong>{l.laneId}</strong></td>
                  <td>{l.direction === "Entry" ? "Giriş" : "Çıkış"}</td>
                  <td>{l.gateGroup}</td>
                  <td>{l.sensor === "Correlated" ? "İlişkili" : "Yok (tahmini)"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
        <section>
          <h2>Son kararlar</h2>
          <table>
            <thead><tr><th>Saat</th><th>Hat</th><th>Sonuç</th><th>Bilet</th></tr></thead>
            <tbody>
              {s.recent.length === 0 && <tr><td colSpan={4} className="muted">Henüz okutma yok</td></tr>}
              {s.recent.slice(0, 15).map((r, i) => (
                <tr key={r.at + r.laneId + i}>
                  <td>{time(r.at)}</td>
                  <td>{r.laneId}</td>
                  <td>
                    <span className={`pill ${r.outcome}`}>{outcomeLabel[r.outcome] ?? r.outcome}</span>{" "}
                    {r.reason !== "Allowed" && (reasonLabel[r.reason] ?? r.reason)}
                    {r.warnings.length > 0 && <span className="muted"> · {r.warnings.map((w) => reasonLabel[w] ?? w).join(", ")}</span>}
                  </td>
                  <td className="mono">{r.ticketRef ?? "—"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      </div>
    </>
  );
}

function CloudView({ s, now }: { s: CloudSummary; now: number }) {
  return (
    <>
      <div className="banner info">
        <strong>{s.exhibitionId}</strong>
        <span>
          Liste sürümü {s.listVersion} · {s.tickets.toLocaleString("tr-TR")} bilet ({s.kioskTickets} kiosk, {s.revokedTickets} iptal)
        </span>
        <div>Bulut görünümü sahadan ulaşan olaylarla sınırlıdır. Saha bağlantısı kesikse sayılar geride kalır.</div>
      </div>

      <section>
        <h2>Saha bağlantıları</h2>
        <table>
          <thead><tr><th>Edge</th><th>Son temas</th><th>Son olay zamanı</th><th className="num">Kesintisiz sıra</th><th className="num">En yüksek sıra</th><th>Durum</th></tr></thead>
          <tbody>
            {s.edges.length === 0 && <tr><td colSpan={6} className="muted">Henüz sahadan veri yok</td></tr>}
            {s.edges.map((e) => {
              const gap = e.maxSeq - e.contiguousSeq;
              return (
                <tr key={e.edgeId + e.epoch}>
                  <td><strong>{e.edgeId}</strong> <span className="muted">dönem {e.epoch}</span></td>
                  <td>{ago(e.lastSeen, now)}</td>
                  <td>{e.lastEventAt ? time(e.lastEventAt) : "—"}</td>
                  <td className="num">{e.contiguousSeq.toLocaleString("tr-TR")}</td>
                  <td className="num">{e.maxSeq.toLocaleString("tr-TR")}</td>
                  <td className={gap > 0 ? "bad" : ""}>{gap > 0 ? `${gap} olayda boşluk` : "Eksiksiz"}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </section>

      <Counts {...s} />
      <Decisions rows={s.decisions} />
    </>
  );
}
