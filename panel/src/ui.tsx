// Ortak bileşenler ve veri kancaları.
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import type { DecisionCount } from "./types";
import { ago, outcomeLabel, reasonLabel, time } from "./labels";
import { message } from "./api";

/** Veriyi çeker, isteğe bağlı aralıkla yeniler. Hata olunca son başarılı veri korunur ve eskidiği gösterilir. */
export function useResource<T>(load: ((signal: AbortSignal) => Promise<T>) | null, deps: unknown[], intervalMs?: number) {
  const [data, setData] = useState<T | null>(null);
  const [okAt, setOkAt] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [tick, setTick] = useState(0);
  const loadRef = useRef(load);
  loadRef.current = load;

  // Kaynak değişince eski veri gösterilmez.
  useEffect(() => {
    setData(null);
    setOkAt(null);
    setError(null);
  }, deps);

  useEffect(() => {
    const fn = loadRef.current;
    if (!fn) return;
    const ctrl = new AbortController();
    fn(ctrl.signal).then(
      (d) => {
        if (ctrl.signal.aborted) return;
        setData(d);
        setOkAt(Date.now());
        setError(null);
      },
      (e) => {
        if (!ctrl.signal.aborted) setError(message(e));
      },
    );
    return () => ctrl.abort();
  }, [...deps, tick]);

  useEffect(() => {
    if (!intervalMs || !loadRef.current) return;
    const id = setInterval(() => setTick((t) => t + 1), intervalMs);
    return () => clearInterval(id);
  }, [intervalMs, ...deps]);

  const reload = useCallback(() => setTick((t) => t + 1), []);
  return { data, okAt, error, reload };
}

export function useNow(ms = 1000) {
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), ms);
    return () => clearInterval(id);
  }, [ms]);
  return now;
}

export function Freshness({ okAt, error, now, staleAfterMs, live }: {
  okAt: number | null; error: string | null; now: number; staleAfterMs: number; live?: string;
}) {
  const stale = okAt !== null && now - okAt > staleAfterMs;
  const bad = !!error || stale;
  return (
    <div className={`freshness ${okAt === null && !error ? "" : bad ? "bad" : "good"}`} role="status">
      {okAt === null && !error && "Bağlanıyor…"}
      {okAt === null && error && `Veri alınamadı: ${error}`}
      {okAt !== null && !bad && `${live ?? "Güncel"} · ${ago(new Date(okAt).toISOString(), now)} güncellendi`}
      {okAt !== null && bad &&
        `ESKİ VERİ · son başarılı okuma ${time(new Date(okAt).toISOString())}${error ? ` · hata: ${error}` : ""}`}
    </div>
  );
}

export function Tile({ label, value, sub, tone }: { label: string; value: number | string; sub?: string; tone?: "warn" | "bad" }) {
  return (
    <div className={`tile ${tone ?? ""}`}>
      <div className="tile-label">{label}</div>
      <div className="tile-value">{typeof value === "number" ? value.toLocaleString("tr-TR") : value}</div>
      {sub && <div className="tile-sub">{sub}</div>}
    </div>
  );
}

export type CountsProps = {
  verifiedEntries: number; estimatedEntries: number; verifiedExits: number; estimatedExits: number;
  uniqueTicketsEntered: number; insideVerified: number; insideEstimated: number; uncertain: number; pending: number;
};

export function Counts(p: CountsProps) {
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

export function Decisions({ rows }: { rows: DecisionCount[] }) {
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
              <td><Pill outcome={r.outcome} /></td>
              <td>{reasonLabel[r.reason] ?? r.reason}</td>
              <td className="num">{r.count.toLocaleString("tr-TR")}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  );
}

export function Pill({ outcome }: { outcome: string }) {
  return <span className={`pill ${outcome}`}>{outcomeLabel[outcome] ?? outcome}</span>;
}

/** Bir işlemi çalıştırır; sürerken düğmeyi kilitler, sonucu veya hatayı yanında gösterir. */
export function Action({ label, run, confirm, kind, disabled, title }: {
  label: string; run: () => Promise<string | void>; confirm?: string; kind?: "danger" | "primary"; disabled?: boolean; title?: string;
}) {
  const [busy, setBusy] = useState(false);
  const [armed, setArmed] = useState(false);
  const [result, setResult] = useState<{ ok: boolean; text: string } | null>(null);
  useEffect(() => {
    if (!armed) return;
    const id = setTimeout(() => setArmed(false), 6000);
    return () => clearTimeout(id);
  }, [armed]);

  const go = async () => {
    if (confirm && !armed) {
      setArmed(true);
      return;
    }
    setArmed(false);
    setBusy(true);
    setResult(null);
    try {
      const text = await run();
      setResult(text ? { ok: true, text } : null);
    } catch (e) {
      setResult({ ok: false, text: message(e) });
    } finally {
      setBusy(false);
    }
  };

  return (
    <span className="action">
      <button className={`btn ${kind ?? ""} ${armed ? "armed" : ""}`} onClick={go} disabled={busy || disabled} title={title}>
        {busy ? "Çalışıyor…" : armed ? `${confirm} Onaylamak için tekrar tıklayın` : label}
      </button>
      {result && <span className={result.ok ? "ok-text" : "bad"}>{result.text}</span>}
    </span>
  );
}

export function ErrorNote({ error }: { error: string | null | undefined }) {
  return error ? <div className="error-note" role="alert">{error}</div> : null;
}

export function Field({ label, children, hint }: { label: string; children: ReactNode; hint?: string }) {
  return (
    <label className="field">
      <span>{label}</span>
      {children}
      {hint && <small className="muted">{hint}</small>}
    </label>
  );
}

export function Empty({ cols, text }: { cols: number; text: string }) {
  return <tr><td colSpan={cols} className="muted">{text}</td></tr>;
}

export function Secret({ title, value, note }: { title: string; value: string; note: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <div className="secret">
      <strong>{title}</strong>
      <code>{value}</code>
      <div className="muted">{note}</div>
      <button className="btn" onClick={async () => { await navigator.clipboard.writeText(value); setCopied(true); }}>
        {copied ? "Kopyalandı" : "Kopyala"}
      </button>
    </div>
  );
}

export function dateTime(iso: string | null | undefined): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleString("tr-TR", { timeZone: "Europe/Istanbul" });
}
