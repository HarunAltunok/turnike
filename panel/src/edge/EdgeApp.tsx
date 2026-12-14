// Yerel Edge paneli: internet olmadan çalışır. Durum 2 sn'de bir yoklanır (yerel ağda canlı bağlantıya gerek yok).
import { useMemo, useState } from "react";
import { Api, ApiError, atLeast, loadSession, saveSession, type Session } from "../api";
import { Login } from "../Login";
import type { EdgeImportResponse, EdgeStatus, SyncResult } from "../types";
import { ago, directionLabel, reasonLabel, time, verdictLabel } from "../labels";
import { Action, Counts, Decisions, Freshness, Pill, useNow, useResource } from "../ui";
import { IssueList } from "../cloud/Imports";

const POLL_MS = 2000;

export function EdgeApp({ base }: { base: string }) {
  const [session, setSession] = useState<Session | null>(() => loadSession("edge"));
  const logout = () => { saveSession("edge", null); setSession(null); };
  const api = useMemo(() => new Api(base, session?.token ?? null, logout), [base, session]);
  const now = useNow();
  const [needsLogin, setNeedsLogin] = useState(false);
  const status = useResource(async (s) => {
    try {
      return await api.get<EdgeStatus>("/api/status", s);
    } catch (e) {
      // Durum ekranı anonim kapalıysa (AllowAnonymousStatus=false) önce giriş istenir.
      if (e instanceof ApiError && e.status === 401) setNeedsLogin(true);
      throw e;
    }
  }, [api], POLL_MS);

  const login = (s: Session) => { saveSession("edge", s); setSession(s); setNeedsLogin(false); };

  if (needsLogin) {
    return <Login base={base} title="Yerel Edge girişi" note="Kutudaki yerel kullanıcı hesabıyla giriş yapın. İnternet gerekmez." onLogin={login} />;
  }

  return (
    <>
      <div className="userbar">
        {session
          ? <>Giriş: <strong>{session.username}</strong> ({session.role}) <button className="link" onClick={async () => { await api.post("/api/auth/logout").catch(() => {}); logout(); }}>Çıkış</button></>
          : <span className="muted">Salt okunur görünüm</span>}
      </div>
      <Freshness okAt={status.okAt} error={status.error} now={now} staleAfterMs={POLL_MS * 3} live="Canlı" />
      {status.data && <EdgeView s={status.data} now={now} />}
      {status.data && session && atLeast(session.role, "operator") && <Operations api={api} s={status.data} reload={status.reload} />}
      {status.data && !session && <OperatorLogin base={base} onLogin={login} />}
    </>
  );
}

function OperatorLogin({ base, onLogin }: { base: string; onLogin: (s: Session) => void }) {
  const [open, setOpen] = useState(false);
  if (!open) return <section><button className="btn" onClick={() => setOpen(true)}>Saha sorumlusu girişi (liste yükleme, yedek, eşitleme)</button></section>;
  return <Login base={base} title="Saha sorumlusu girişi" note="Liste yükleme, eşitleme, yedek ve saat onayı için." onLogin={onLogin} />;
}

function EdgeView({ s, now }: { s: EdgeStatus; now: number }) {
  const fenced = s.authority?.fence;
  return (
    <>
      <div className={`banner ${s.ready ? "ok" : "down"}`}>
        <strong>{s.ready ? "Girişe hazır" : "Girişe hazır değil · çıkışlar serbest"}</strong>
        <span>{s.edgeId} · {s.exhibitionId} · liste sürümü {s.listVersion} · {s.ticketCount.toLocaleString("tr-TR")} bilet ({s.kioskTicketCount} kiosk)</span>
        {!s.ready && <ul>{s.notReadyReasons.map((r) => <li key={r}>{r}</li>)}</ul>}
        {!s.clockTrusted && <div>Saat güvenilmez: girişler görevliye yönlendiriliyor. Saati kontrol edip onaylayın.</div>}
        {!s.storageHealthy && <div>Depolama yazılamıyor: yeni giriş izni verilmiyor.</div>}
        {fenced && <div>Karar yetkisi {fenced.holderEdgeId} kutusuna geçti (dönem {fenced.holderEpoch}). Bu kutu giriş izni vermiyor; çıkışlar açık.</div>}
        {s.authority?.gapUnresolved && <div>Devralma sonrası eski kutunun son olayları eksik olabilir. Kontrol edip onaylayın.</div>}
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
              {s.cloudLive?.enabled && <><dt>Canlı kanal (SignalR)</dt><dd className={s.cloudLive.connected ? "" : "warn"}>{s.cloudLive.connected ? "bağlı" : "kopuk, periyodik eşitleme sürüyor"}</dd></>}
              {s.sync.authority && <><dt>Bulutun yetki görüşü</dt><dd>{verdictLabel[s.sync.authority.verdict] ?? s.sync.authority.verdict} · {s.sync.authority.holderEdgeId} (dönem {s.sync.authority.epoch})</dd></>}
            </dl>
          )}
          <h2>Yedek</h2>
          {!s.backup?.enabled && <p className="muted">Otomatik yedek kapalı.</p>}
          {s.backup?.enabled && (
            <dl>
              <dt>Son başarılı</dt><dd className={s.backup.consecutiveFailures > 0 ? "warn" : ""}>{ago(s.backup.lastSuccessAt, now)}</dd>
              <dt>Aralık</dt><dd>{s.backup.intervalMinutes} dk</dd>
              <dt>Son hata</dt><dd className={s.backup.lastError ? "bad" : ""}>{s.backup.lastError ?? "yok"}</dd>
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
          <p className="note">Hat tanımları kutunun yapılandırma dosyasındadır (edge.json, Lanes); değişiklik servis yeniden başlatılınca geçerli olur.</p>
          <table>
            <thead><tr><th>Hat</th><th>Yön</th><th>Grup</th><th>Sensör</th><th>Cihaz</th><th>Kapı komutu</th></tr></thead>
            <tbody>
              {s.lanes.map((l) => {
                const d = s.devices?.find((x) => x.laneId === l.laneId);
                const failed = d ? d.commandsNotApplied + d.commandsUnknown + d.commandsExpired : 0;
                return (
                  <tr key={l.laneId}>
                    <td><strong>{l.laneId}</strong></td>
                    <td>{directionLabel[l.direction] ?? l.direction}</td>
                    <td>{l.gateGroup}</td>
                    <td>{l.sensor === "Correlated" ? "İlişkili" : "Yok (tahmini)"}</td>
                    <td>
                      {d?.online === true && <span>MQTT bağlı{d.firmware ? ` · ${d.firmware}` : ""}</span>}
                      {d?.online === false && <span className="warn">MQTT kopuk · {ago(d.onlineChangedAt, now)}</span>}
                      {d?.online == null && <span className="muted">son temas {ago(d?.lastContact ?? null, now)}</span>}
                      {d && d.authFailures > 0 && <div className="bad">{d.authFailures} hatalı anahtar</div>}
                    </td>
                    <td>
                      {d && d.commandsDelivered + failed === 0 && <span className="muted">—</span>}
                      {d && d.commandsDelivered + failed > 0 && <span className={failed > 0 ? "warn" : ""}>{d.commandsDelivered} teyitli{failed > 0 ? ` · ${failed} sorunlu` : ""}</span>}
                      {d?.lastCommandError && <div className="muted">{d.lastCommandError}</div>}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
          {s.deviceBroker?.enabled && (
            <p className="note">
              Cihaz MQTT aracısı: {s.deviceBroker.running ? `dinliyor (${[s.deviceBroker.port, s.deviceBroker.tlsPort && `TLS ${s.deviceBroker.tlsPort}`].filter(Boolean).join(", ")})` : `çalışmıyor${s.deviceBroker.lastError ? ": " + s.deviceBroker.lastError : ""}`}
              {" · "}{s.deviceBroker.connectedDevices} bağlı cihaz{s.deviceBroker.rejected > 0 ? ` · ${s.deviceBroker.rejected} reddedilen istek` : ""}
            </p>
          )}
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
                    <Pill outcome={r.outcome} />{" "}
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

function Operations({ api, s, reload }: { api: Api; s: EdgeStatus; reload: () => void }) {
  const [file, setFile] = useState<File | null>(null);
  const [preview, setPreview] = useState<EdgeImportResponse | null>(null);
  const upload = async (activate: boolean) => {
    if (!file) throw new Error("Önce dosya seçin.");
    const r = await api.post<EdgeImportResponse>(`/api/admin/lists/import?activate=${activate}`, file);
    setPreview(r);
    reload();
    if (!activate) return `${r.valid} geçerli satır, ${r.errorCount} hata, ${r.warningCount} uyarı`;
    const a = r.activation;
    if (!a) return "Etkinleştirilmedi.";
    return a.error ? `Etkinleştirilmedi: ${a.error}` : `Sürüm ${a.version}: ${a.added} yeni, ${a.updated} değişen, ${a.unchanged} aynı`;
  };

  return (
    <section>
      <h2>Saha işlemleri</h2>
      <div className="ops">
        <Action label="Şimdi eşitle" run={async () => {
          const r = await api.post<SyncResult>("/api/admin/sync");
          reload();
          return r.error ? `Eşitleme hatası: ${r.error}` : `Gönderilen ${r.sent}, kabul ${r.accepted}, çakışma ${r.conflicts}`;
        }} />
        <Action label="Şimdi yedek al" run={async () => {
          const r = await api.post<{ path: string }>("/api/admin/backup");
          reload();
          return `Yedek: ${r.path}`;
        }} />
        {!s.clockTrusted && (
          <Action label="Saati onayla" kind="primary" confirm="Kutunun saati doğru mu?" run={async () => {
            await api.post("/api/admin/clock/confirm");
            reload();
            return "Saat onaylandı.";
          }} />
        )}
        {s.authority?.gapUnresolved && (
          <Action label="Devralma boşluğunu onayla" kind="danger" confirm="Eski kutunun eksik olayları kabul edildi mi?" run={async () => {
            await api.post("/api/admin/takeover/confirm-gap");
            reload();
            return "Onaylandı.";
          }} />
        )}
      </div>

      <h3>Yerel liste yükleme (CSV veya Excel)</h3>
      <p className="note">
        Bulut bağlantısı yoksa kullanılır. Önce kontrol edilir; kritik hata varsa çalışan liste korunur.
        Bulut sonradan farklı bir liste yayımlarsa bulutun listesi geçerli olur.
      </p>
      <div className="ops">
        <input type="file" accept=".csv,.txt,.xlsx" onChange={(e) => { setFile(e.target.files?.[0] ?? null); setPreview(null); }} />
        <Action label="Kontrol et" disabled={!file} run={() => upload(false)} />
        <Action label="Etkinleştir" kind="primary" disabled={!file || !preview?.canActivate || preview.activation !== null}
          confirm="Liste kutuda hemen geçerli olur." run={() => upload(true)} />
      </div>
      {preview && <IssueList issues={preview.issues} />}
    </section>
  );
}
