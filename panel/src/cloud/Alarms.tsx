// İzleme ve alarm (Master 14.2): açık alarmlar, üstlenme ve aksiyon notu, kapanmış alarm geçmişi, kutu sağlık sinyalleri.
import { useState } from "react";
import type { Alarm, EdgeHealth } from "../types";
import { ago, alarmKindLabel } from "../labels";
import { Action, Empty, ErrorNote, dateTime, useNow, useResource } from "../ui";
import { enc, type Ctx } from "./ctx";

export function useOpenAlarms(ctx: Ctx) {
  return useResource((s) => ctx.api.get<Alarm[]>(`/api/alarms?open=true${ctx.tq ? `&${ctx.tq}` : ""}`, s),
    [ctx.api, ctx.tq, ctx.rev.alarms], 15_000);
}

export function AlarmBanner({ alarms, onOpen }: { alarms: Alarm[] | null; onOpen: () => void }) {
  if (!alarms || alarms.length === 0) return null;
  const critical = alarms.filter((a) => a.severity === "critical").length;
  const unowned = alarms.filter((a) => !a.acknowledgedAt).length;
  return (
    <div className={`banner ${critical > 0 ? "down" : "info"}`}>
      <strong>{alarms.length} açık alarm{critical > 0 ? ` · ${critical} kritik` : ""}{unowned > 0 ? ` · ${unowned} sahipsiz` : ""}</strong>
      <span>{alarms.slice(0, 3).map((a) => alarmKindLabel[a.kind] ?? a.kind).join(", ")}{alarms.length > 3 ? "…" : ""}{" "}
        <button className="link" onClick={onOpen}>Alarmlara git</button></span>
    </div>
  );
}

export function AlarmsTab({ ctx, open }: { ctx: Ctx; open: ReturnType<typeof useOpenAlarms> }) {
  const now = useNow(5000);
  const [onlyThis, setOnlyThis] = useState(false);
  const history = useResource((s) => ctx.api.get<Alarm[]>(`/api/alarms?limit=100${ctx.tq ? `&${ctx.tq}` : ""}`, s),
    [ctx.api, ctx.tq, ctx.rev.alarms], 60_000);
  const filter = (a: Alarm) => !onlyThis || a.exhibitionId === ctx.exhibition;
  const openList = (open.data ?? []).filter(filter);
  const closed = (history.data ?? []).filter((a) => a.clearedAt && filter(a));

  return (
    <>
      <section>
        <h2>Açık alarmlar</h2>
        <p className="note">
          Alarm koşul sürdükçe açık kalır, koşul geçince kendiliğinden kapanır. Üstlenen kişi ve aldığı aksiyon kayda geçer.
          Açılış ve kapanış "alarm" kategorili webhook ile nöbetçi telefonuna da iletilebilir.
        </p>
        {ctx.exhibition && (
          <label className="check"><input type="checkbox" checked={onlyThis} onChange={(e) => setOnlyThis(e.target.checked)} /> Yalnız seçili etkinlik ({ctx.exhibition})</label>
        )}
        <ErrorNote error={open.error} />
        <table>
          <thead><tr><th>Önem</th><th>Alarm</th><th>Yer</th><th>Açıklama</th><th>İlk görülme</th><th>Sorumlu ve aksiyon</th></tr></thead>
          <tbody>
            {openList.length === 0 && <Empty cols={6} text="Açık alarm yok" />}
            {openList.map((a) => <OpenRow key={a.alarmId} a={a} ctx={ctx} now={now} reload={open.reload} />)}
          </tbody>
        </table>
      </section>
      <section>
        <h2>Kapanmış alarmlar</h2>
        <ErrorNote error={history.error} />
        <table>
          <thead><tr><th>Alarm</th><th>Yer</th><th>Açıldı</th><th>Kapandı</th><th>Süre</th><th>Sorumlu ve aksiyon</th></tr></thead>
          <tbody>
            {closed.length === 0 && <Empty cols={6} text="Kayıt yok" />}
            {closed.map((a) => (
              <tr key={a.alarmId}>
                <td>{alarmKindLabel[a.kind] ?? a.kind}</td>
                <td>{where(a)}</td>
                <td>{dateTime(a.firstSeen)}</td>
                <td>{dateTime(a.clearedAt)}</td>
                <td>{duration(a.firstSeen, a.clearedAt!)}</td>
                <td>{a.acknowledgedBy ? <>{a.acknowledgedBy}{a.note && <div className="muted">{a.note}</div>}</> : <span className="muted">üstlenilmedi</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>
    </>
  );
}

function OpenRow({ a, ctx, now, reload }: { a: Alarm; ctx: Ctx; now: number; reload: () => void }) {
  const [note, setNote] = useState("");
  return (
    <tr>
      <td><span className={`pill ${a.severity === "critical" ? "Deny" : "Review"}`}>{a.severity === "critical" ? "Kritik" : "Uyarı"}</span></td>
      <td><strong>{alarmKindLabel[a.kind] ?? a.kind}</strong></td>
      <td>{where(a)}</td>
      <td>{a.message}</td>
      <td>{ago(a.firstSeen, now)}<div className="muted">son {ago(a.lastSeen, now)}</div></td>
      <td>
        {a.acknowledgedBy && <div>{a.acknowledgedBy} · {ago(a.acknowledgedAt, now)}{a.note && <div className="muted">{a.note}</div>}</div>}
        {ctx.canOperate && (
          <div className="ops">
            <input value={note} onChange={(e) => setNote(e.target.value)} placeholder="Alınan aksiyon" maxLength={1000} />
            <Action label={a.acknowledgedBy ? "Notu güncelle" : "Üstlen"} kind="primary" run={async () => {
              await ctx.api.post(`/api/alarms/${a.alarmId}/ack`, { note: note.trim() || null, tenantId: ctx.tenant });
              setNote("");
              reload();
            }} />
          </div>
        )}
      </td>
    </tr>
  );
}

export function EdgeHealthTable({ ctx }: { ctx: Ctx }) {
  const now = useNow(5000);
  const h = useResource((s) => ctx.api.get<EdgeHealth[]>(`/api/edge-health${ctx.tq ? `?${ctx.tq}` : ""}`, s), [ctx.api, ctx.tq], 10_000);
  const rows = (h.data ?? []).filter((e) => e.exhibitionId === ctx.exhibition);
  return (
    <section>
      <h2>Kutu sağlık sinyali</h2>
      <p className="note">Kutular buluta 10 sn'de bir sağlık özeti gönderir. Üç sinyal gelmezse "kutu sessiz" alarmı açılır.</p>
      <ErrorNote error={h.error} />
      <table>
        <thead><tr><th>Edge</th><th>Son sinyal</th><th>Girişe hazır</th><th className="num">Liste</th><th className="num">Bekleyen olay</th><th className="num">p95</th><th>Disk</th><th>Son yedek</th><th>Sürüm</th></tr></thead>
        <tbody>
          {rows.length === 0 && <Empty cols={9} text="Bu etkinlik için sinyal yok" />}
          {rows.map((e) => {
            const b = e.heartbeat;
            const stale = e.ageSeconds > 30;
            return (
              <tr key={e.edgeId}>
                <td><strong>{e.edgeId}</strong>{b.fenced && <div className="muted">yetkisiz (eski kutu)</div>}</td>
                <td className={stale ? "bad" : ""}>{ago(e.receivedAt, now)}</td>
                <td className={b.ready ? "ok-text" : "bad"}>{b.ready ? "Evet" : `Hayır: ${b.notReady.join("; ")}`}</td>
                <td className="num">{b.listVersion}</td>
                <td className={`num ${b.outboxPending > 0 ? "warn" : ""}`}>{b.outboxPending.toLocaleString("tr-TR")}</td>
                <td className="num">{b.latencyP95Ms} ms</td>
                <td>{b.diskFreeBytes == null ? "—" : `${(b.diskFreeBytes / 1024 ** 3).toFixed(1)} GB`}</td>
                <td>{b.backupEnabled ? ago(b.lastBackupAt, now) : <span className="muted">kapalı</span>}</td>
                <td className="mono">{b.version}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </section>
  );
}

function where(a: Alarm) {
  return [a.exhibitionId, a.edgeId, a.laneId].filter(Boolean).join(" · ") || "—";
}

function duration(from: string, to: string) {
  const s = Math.max(0, (Date.parse(to) - Date.parse(from)) / 1000);
  if (s < 90) return `${Math.round(s)} sn`;
  if (s < 5400) return `${Math.round(s / 60)} dk`;
  return `${(s / 3600).toFixed(1)} sa`;
}

export { enc };
