// Yönetim ekranları: etkinlik, kullanıcı ve cihaz, entegrasyon (API anahtarı + webhook), denetim kaydı, platform.
import { useState } from "react";
import type { AuditEntry, EdgeDevice, SignedCodeResult, SigningKey, Exhibition, IntegrationClient, Tenant, User, WebhookDelivery, WebhookEndpoint } from "../types";
import { deliveryStatusLabel, roleLabel, webhookCategories } from "../labels";
import { atLeast } from "../api";
import { Action, Empty, ErrorNote, Field, Secret, dateTime, useResource } from "../ui";
import { enc, type Ctx } from "./ctx";

const amp = (tq: string) => (tq ? `&${tq}` : "");
const q = (tq: string) => (tq ? `?${tq}` : "");

// ---- Etkinlikler ----

export function ExhibitionsTab({ ctx, exhibitions, onCreated }: { ctx: Ctx; exhibitions: Exhibition[]; onCreated: (id: string) => void }) {
  const [id, setId] = useState("");
  const [name, setName] = useState("");
  const [days, setDays] = useState("");
  const [tz, setTz] = useState("Europe/Istanbul");
  const [reentry, setReentry] = useState("Warn");
  const [timeout, setTimeoutMs] = useState(8000);

  return (
    <>
      <section>
        <h2>Etkinlikler</h2>
        <table>
          <thead><tr><th>Kimlik</th><th>Ad</th><th>Günler</th><th>Tekrar giriş</th><th className="num">Liste sürümü</th><th>Oluşturuldu</th></tr></thead>
          <tbody>
            {exhibitions.length === 0 && <Empty cols={6} text="Henüz etkinlik yok" />}
            {exhibitions.map((e) => (
              <tr key={e.exhibitionId}>
                <td className="mono">{e.exhibitionId}</td><td>{e.name}</td><td>{e.days.join(", ")}</td>
                <td>{reentryLabel[e.reentryMode] ?? e.reentryMode}</td><td className="num">{e.listVersion}</td><td>{dateTime(e.createdAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>
      {ctx.exhibition && <RetentionPanel ctx={ctx} />}
      {ctx.isAdmin && (
        <section>
          <h2>Yeni etkinlik</h2>
          <p className="note">Kimlik sonradan değişmez; kutuların yapılandırmasında ve kayıt firması API'sinde kullanılır (ör. ifm-2027).</p>
          <div className="form-grid">
            <Field label="Kimlik"><input value={id} onChange={(e) => setId(e.target.value)} placeholder="ifm-2027" /></Field>
            <Field label="Ad"><input value={name} onChange={(e) => setName(e.target.value)} placeholder="İstanbul Fuarı 2027" /></Field>
            <Field label="Günler" hint="YYYY-AA-GG, virgülle"><input value={days} onChange={(e) => setDays(e.target.value)} placeholder="2027-03-10, 2027-03-11" /></Field>
            <Field label="Saat dilimi"><input value={tz} onChange={(e) => setTz(e.target.value)} /></Field>
            <Field label="Tekrar giriş (içeride görünen bilet)">
              <select value={reentry} onChange={(e) => setReentry(e.target.value)}>
                {Object.entries(reentryLabel).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
              </select>
            </Field>
            <Field label="Bekleyen izin süresi (ms)" hint="Turnike dönmezse izin bu süre sonunda düşer">
              <input type="number" min={2000} max={60000} value={timeout} onChange={(e) => setTimeoutMs(Number(e.target.value))} />
            </Field>
          </div>
          <Action label="Oluştur" kind="primary" disabled={!id.trim() || !name.trim() || !days.trim()} run={async () => {
            const list = days.split(/[,\s]+/).map((d) => d.trim()).filter(Boolean);
            await ctx.api.post("/api/exhibitions", {
              exhibitionId: id.trim(), name: name.trim(), timeZone: tz.trim(), days: list, reentryMode: reentry,
              pendingGrantTimeoutMs: timeout, tenantId: ctx.tenant,
            });
            onCreated(id.trim());
            setId(""); setName(""); setDays("");
            return "Oluşturuldu.";
          }} />
        </section>
      )}
    </>
  );
}

const reentryLabel: Record<string, string> = { Off: "Serbest", Warn: "Uyar, kabul et", Block: "Reddet (belirsizse görevli)" };

// ---- Kullanıcılar ve cihazlar ----

export function UsersTab({ ctx }: { ctx: Ctx }) {
  const users = useResource((s) => ctx.api.get<User[]>(`/api/users${q(ctx.tq)}`, s), [ctx.api, ctx.tq]);
  const edges = useResource((s) => ctx.api.get<EdgeDevice[]>("/api/edges", s), [ctx.api]);
  const [username, setUsername] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [password, setPassword] = useState("");
  const [role, setRole] = useState("viewer");
  const [resetFor, setResetFor] = useState<string | null>(null);
  const [newPassword, setNewPassword] = useState("");
  const grantable = ["tenant_admin", "operator", "viewer"].filter((r) => atLeast(ctx.me.role, r));

  return (
    <>
      <section>
        <h2>Kullanıcılar</h2>
        <ErrorNote error={users.error} />
        <table>
          <thead><tr><th>Kullanıcı</th><th>Ad</th><th>Rol</th><th>Durum</th><th>Oluşturuldu</th><th></th></tr></thead>
          <tbody>
            {users.data?.length === 0 && <Empty cols={6} text="Kullanıcı yok" />}
            {users.data?.map((u) => (
              <tr key={u.userId}>
                <td className="mono">{u.username}</td>
                <td>{u.displayName}</td>
                <td>{roleLabel[u.role] ?? u.role}</td>
                <td className={u.disabled ? "bad" : ""}>
                  {u.disabled ? "Kapalı" : "Açık"}
                  {u.lockedUntil && Date.parse(u.lockedUntil) > Date.now() && <span className="warn"> · kilitli ({dateTime(u.lockedUntil)})</span>}
                </td>
                <td>{dateTime(u.createdAt)}</td>
                <td className="row-actions">
                  {u.username !== ctx.me.username && (
                    <Action label={u.disabled ? "Aç" : "Kapat"} kind={u.disabled ? undefined : "danger"}
                      confirm={u.disabled ? undefined : "Oturumları da kapanır."}
                      run={async () => { await ctx.api.post(`/api/users/${u.userId}/${u.disabled ? "enable" : "disable"}`); users.reload(); }} />
                  )}
                  <button className="btn" onClick={() => { setResetFor(u.userId); setNewPassword(""); }}>Parola sıfırla</button>
                  {resetFor === u.userId && (
                    <span className="inline-form">
                      <input type="password" autoComplete="new-password" placeholder="Yeni parola" value={newPassword} onChange={(e) => setNewPassword(e.target.value)} />
                      <Action label="Kaydet" disabled={newPassword.length < 1} run={async () => {
                        await ctx.api.post(`/api/users/${u.userId}/password`, { password: newPassword });
                        setResetFor(null);
                        return "Parola değişti; açık oturumlar kapandı.";
                      }} />
                    </span>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>
      <section>
        <h2>Yeni kullanıcı</h2>
        <p className="note">Hat görevlisi için "İzleyici" yeterlidir: QR kodlarını ve toplu dışa aktarımı göremez.</p>
        <div className="form-grid">
          <Field label="Kullanıcı adı"><input value={username} onChange={(e) => setUsername(e.target.value)} autoComplete="off" /></Field>
          <Field label="Ad soyad"><input value={displayName} onChange={(e) => setDisplayName(e.target.value)} /></Field>
          <Field label="Parola" hint="En az 12 karakter"><input type="password" autoComplete="new-password" value={password} onChange={(e) => setPassword(e.target.value)} /></Field>
          <Field label="Rol">
            <select value={role} onChange={(e) => setRole(e.target.value)}>
              {grantable.map((r) => <option key={r} value={r}>{roleLabel[r]}</option>)}
            </select>
          </Field>
        </div>
        <Action label="Oluştur" kind="primary" disabled={!username.trim() || !password} run={async () => {
          await ctx.api.post("/api/users", { username: username.trim(), displayName: displayName.trim() || username.trim(), password, role, tenantId: ctx.tenant });
          setUsername(""); setDisplayName(""); setPassword("");
          users.reload();
          return "Oluşturuldu.";
        }} />
      </section>
      <section>
        <h2>Edge cihazları</h2>
        <p className="note">Cihaz kaydı ve sertifika işlemleri platform yöneticisi tarafından yapılır.</p>
        <ErrorNote error={edges.error} />
        <EdgeTable edges={(edges.data ?? []).filter((e) => !ctx.tenant || e.tenantId === ctx.tenant)} />
      </section>
    </>
  );
}

function EdgeTable({ edges, onRevoke }: { edges: EdgeDevice[]; onRevoke?: (edgeId: string) => Promise<void> }) {
  return (
    <table>
      <thead><tr><th>Edge</th><th>Firma</th><th>Ad</th><th>Sertifikalar</th><th>Durum</th>{onRevoke && <th></th>}</tr></thead>
      <tbody>
        {edges.length === 0 && <Empty cols={onRevoke ? 6 : 5} text="Kayıtlı cihaz yok" />}
        {edges.map((e) => (
          <tr key={e.edgeId}>
            <td className="mono">{e.edgeId}</td><td>{e.tenantId}</td><td>{e.name}</td>
            <td>
              {e.certificates.length === 0 && <span className="muted">yok (API anahtarı)</span>}
              {e.certificates.map((c) => (
                <div key={c.thumbprint} className={c.revoked || Date.parse(c.notAfter) < Date.now() ? "bad" : ""}>
                  <span className="mono">{c.thumbprint.slice(0, 16)}…</span> · {dateTime(c.notAfter)} tarihine kadar{c.revoked && " · iptal"}
                </div>
              ))}
            </td>
            <td className={e.revoked ? "bad" : ""}>{e.revoked ? "İptal" : "Etkin"}</td>
            {onRevoke && <td>{!e.revoked && <Action label="İptal et" kind="danger" confirm="Cihaz buluta bağlanamaz." run={() => onRevoke(e.edgeId)} />}</td>}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

// ---- Entegrasyon ----

export function IntegrationsTab({ ctx, exhibitions }: { ctx: Ctx; exhibitions: Exhibition[] }) {
  return (
    <>
      <IntegrationClients ctx={ctx} exhibitions={exhibitions} />
      <Webhooks ctx={ctx} exhibitions={exhibitions} />
      <SigningKeys ctx={ctx} />
    </>
  );
}

function ExhibitionPicker({ exhibitions, value, onChange }: { exhibitions: Exhibition[]; value: string[]; onChange: (v: string[]) => void }) {
  return (
    <div className="checks">
      <label className="check"><input type="checkbox" checked={value.length === 0} onChange={() => onChange([])} /> Tüm etkinlikler</label>
      {exhibitions.map((e) => (
        <label key={e.exhibitionId} className="check">
          <input type="checkbox" checked={value.includes(e.exhibitionId)}
            onChange={(ev) => onChange(ev.target.checked ? [...value, e.exhibitionId] : value.filter((x) => x !== e.exhibitionId))} />
          {e.exhibitionId}
        </label>
      ))}
    </div>
  );
}

function IntegrationClients({ ctx, exhibitions }: { ctx: Ctx; exhibitions: Exhibition[] }) {
  const clients = useResource((s) => ctx.api.get<IntegrationClient[]>(`/api/integrations${q(ctx.tq)}`, s), [ctx.api, ctx.tq]);
  const [clientId, setClientId] = useState("");
  const [name, setName] = useState("");
  const [scope, setScope] = useState<string[]>([]);
  const [issued, setIssued] = useState<{ clientId: string; key: string } | null>(null);

  return (
    <section>
      <h2>Kayıt firması API erişimi</h2>
      <p className="note">
        Kayıt firması biletleri <code>/api/integration/v1</code> ile gönderir. Anahtar yalnız oluşturulduğu anda bir kez gösterilir;
        değiştirmek için yeni anahtar üretip eskisini iptal edin (ikisi bir süre birlikte çalışır).
      </p>
      {issued && <Secret title={`${issued.clientId} için yeni anahtar`} value={issued.key} note="Bu anahtar bir daha gösterilmeyecek. Güvenli kanalla iletin." />}
      <ErrorNote error={clients.error} />
      <table>
        <thead><tr><th>İstemci</th><th>Kapsam</th><th>Anahtarlar</th><th>Durum</th><th></th></tr></thead>
        <tbody>
          {clients.data?.length === 0 && <Empty cols={5} text="Henüz entegrasyon yok" />}
          {clients.data?.map((c) => (
            <tr key={c.clientId}>
              <td><strong>{c.name}</strong><div className="mono muted">{c.clientId}</div></td>
              <td>{c.exhibitions ? c.exhibitions.join(", ") : "Tüm etkinlikler"}</td>
              <td>
                {c.keys.map((k) => (
                  <div key={k.keyId} className={k.revokedAt ? "muted strike" : ""}>
                    <span className="mono">{k.keyId}</span> · son kullanım {k.lastUsedAt ? dateTime(k.lastUsedAt) : "hiç"}
                    {!k.revokedAt && (
                      <Action label="İptal" kind="danger" confirm="Bu anahtarla gelen istekler reddedilecek." run={async () => {
                        await ctx.api.post(`/api/integrations/${enc(c.clientId)}/keys/${enc(k.keyId)}/revoke${q(ctx.tq)}`);
                        clients.reload();
                      }} />
                    )}
                  </div>
                ))}
              </td>
              <td className={c.disabledAt ? "bad" : ""}>{c.disabledAt ? "Kapalı" : "Açık"}</td>
              <td className="row-actions">
                <Action label="Yeni anahtar" run={async () => {
                  const r = await ctx.api.post<{ key: string }>(`/api/integrations/${enc(c.clientId)}/keys${q(ctx.tq)}`);
                  setIssued({ clientId: c.clientId, key: r.key });
                  clients.reload();
                }} />
                <Action label={c.disabledAt ? "Aç" : "Kapat"} kind={c.disabledAt ? undefined : "danger"} confirm={c.disabledAt ? undefined : "Tüm anahtarları durur."}
                  run={async () => {
                    await ctx.api.post(`/api/integrations/${enc(c.clientId)}/disable?enable=${!!c.disabledAt}${amp(ctx.tq)}`);
                    clients.reload();
                  }} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <h3>Yeni entegrasyon</h3>
      <div className="form-grid">
        <Field label="İstemci kimliği"><input value={clientId} onChange={(e) => setClientId(e.target.value)} placeholder="kayit-firmasi" /></Field>
        <Field label="Ad"><input value={name} onChange={(e) => setName(e.target.value)} placeholder="Kayıt Firması A.Ş." /></Field>
      </div>
      <ExhibitionPicker exhibitions={exhibitions} value={scope} onChange={setScope} />
      <Action label="Oluştur ve anahtar üret" kind="primary" disabled={!clientId.trim() || !name.trim()} run={async () => {
        const r = await ctx.api.post<{ key: string }>("/api/integrations", {
          clientId: clientId.trim(), name: name.trim(), exhibitions: scope.length ? scope : null, tenantId: ctx.tenant,
        });
        setIssued({ clientId: clientId.trim(), key: r.key });
        setClientId(""); setName(""); setScope([]);
        clients.reload();
      }} />
    </section>
  );
}

function Webhooks({ ctx, exhibitions }: { ctx: Ctx; exhibitions: Exhibition[] }) {
  const hooks = useResource((s) => ctx.api.get<WebhookEndpoint[]>(`/api/webhooks${q(ctx.tq)}`, s), [ctx.api, ctx.tq], 15_000);
  const [url, setUrl] = useState("");
  const [cats, setCats] = useState<string[]>(["pass", "ticket"]);
  const [scope, setScope] = useState<string[]>([]);
  const [secret, setSecret] = useState<{ title: string; value: string } | null>(null);
  const [selected, setSelected] = useState<string | null>(null);

  return (
    <section>
      <h2>Webhook hedefleri</h2>
      <p className="note">
        Olaylar imzalı (HMAC-SHA256, <code>Turnike-Signature</code>) ve sırayla gönderilir; hedef yanıt vermezse artan aralıklarla
        yeniden denenir. Gizli anahtar yalnız oluşturulduğunda veya yenilendiğinde gösterilir; yenilemede eski anahtar 24 saat geçerli kalır.
      </p>
      {secret && <Secret title={secret.title} value={secret.value} note="Bu anahtar bir daha gösterilmeyecek." />}
      <ErrorNote error={hooks.error} />
      <table>
        <thead><tr><th>Adres</th><th>Kategoriler</th><th>Kapsam</th><th>Teslimat</th><th>Durum</th><th></th></tr></thead>
        <tbody>
          {hooks.data?.length === 0 && <Empty cols={6} text="Henüz webhook yok" />}
          {hooks.data?.map((h) => (
            <tr key={h.endpointId} className={selected === h.endpointId ? "selected" : ""}>
              <td className="mono wrap">{h.url}</td>
              <td>{h.categories.join(", ")}</td>
              <td>{h.exhibitions ? h.exhibitions.join(", ") : "Tümü"}</td>
              <td>
                <span className="ok-text">{h.deliveries.delivered} teslim</span> · {h.deliveries.pending} bekliyor
                {(h.deliveries.failed > 0 || h.deliveries.dead > 0) && <span className="bad"> · {h.deliveries.failed + h.deliveries.dead} başarısız</span>}
              </td>
              <td className={h.enabled ? "" : "bad"}>{h.enabled ? "Açık" : "Kapalı"}</td>
              <td className="row-actions">
                <button className="btn" onClick={() => setSelected(selected === h.endpointId ? null : h.endpointId)}>Teslimatlar</button>
                <Action label="Deneme gönder" run={async () => { await ctx.api.post(`/api/webhooks/${h.endpointId}/ping${q(ctx.tq)}`); return "Sıraya alındı."; }} />
                <Action label="Anahtarı yenile" confirm="Eski anahtar 24 saat daha geçerli." run={async () => {
                  const r = await ctx.api.post<{ secret: string; secretVersion: number }>(`/api/webhooks/${h.endpointId}/rotate-secret${q(ctx.tq)}`);
                  setSecret({ title: `Yeni gizli anahtar (sürüm ${r.secretVersion})`, value: r.secret });
                  hooks.reload();
                }} />
                <Action label={h.enabled ? "Kapat" : "Aç"} run={async () => {
                  await ctx.api.post(`/api/webhooks/${h.endpointId}/enabled?enabled=${!h.enabled}${amp(ctx.tq)}`);
                  hooks.reload();
                }} />
                <Action label="Sil" kind="danger" confirm="Bekleyen teslimatlar da silinir." run={async () => {
                  await ctx.api.del(`/api/webhooks/${h.endpointId}${q(ctx.tq)}`);
                  hooks.reload();
                }} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {selected && <Deliveries ctx={ctx} endpointId={selected} />}
      <h3>Yeni webhook</h3>
      <div className="form-grid">
        <Field label="Adres (HTTPS)"><input value={url} onChange={(e) => setUrl(e.target.value)} placeholder="https://kayit.example.com/turnike" /></Field>
      </div>
      <div className="checks">
        {webhookCategories.map((c) => (
          <label key={c.id} className="check">
            <input type="checkbox" checked={cats.includes(c.id)} onChange={(e) => setCats(e.target.checked ? [...cats, c.id] : cats.filter((x) => x !== c.id))} />
            {c.label}
          </label>
        ))}
      </div>
      <ExhibitionPicker exhibitions={exhibitions} value={scope} onChange={setScope} />
      <Action label="Ekle" kind="primary" disabled={!url.trim() || cats.length === 0} run={async () => {
        const r = await ctx.api.post<{ secret: string }>("/api/webhooks", {
          url: url.trim(), categories: cats, exhibitions: scope.length ? scope : null, tenantId: ctx.tenant,
        });
        setSecret({ title: "Gizli anahtar", value: r.secret });
        setUrl("");
        hooks.reload();
      }} />
    </section>
  );
}

function Deliveries({ ctx, endpointId }: { ctx: Ctx; endpointId: string }) {
  const [status, setStatus] = useState("");
  const d = useResource((s) => ctx.api.get<WebhookDelivery[]>(`/api/webhooks/deliveries?endpointId=${endpointId}&status=${status}&limit=100${amp(ctx.tq)}`, s),
    [ctx.api, endpointId, status, ctx.tq], 10_000);
  return (
    <div className="sub">
      <Field label="Durum">
        <select value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="">Tümü</option>
          {Object.entries(deliveryStatusLabel).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
        </select>
      </Field>
      <ErrorNote error={d.error} />
      <div className="scroll">
        <table>
          <thead><tr><th>Oluştu</th><th>Tür</th><th>Etkinlik</th><th>Durum</th><th className="num">Deneme</th><th>Son yanıt</th><th>Sonraki deneme</th><th></th></tr></thead>
          <tbody>
            {d.data?.length === 0 && <Empty cols={8} text="Teslimat yok" />}
            {d.data?.map((x) => (
              <tr key={x.deliveryId}>
                <td>{dateTime(x.createdAt)}</td>
                <td className="mono">{x.type}</td>
                <td>{x.exhibitionId ?? "—"}</td>
                <td className={x.status === "delivered" ? "ok-text" : x.status === "failed" || x.status === "dead" ? "bad" : "warn"}>{deliveryStatusLabel[x.status] ?? x.status}</td>
                <td className="num">{x.attempts}</td>
                <td>{x.lastStatusCode ?? "—"}{x.lastError && <div className="muted wrap">{x.lastError}</div>}</td>
                <td>{x.status === "pending" ? dateTime(x.nextAttemptAt) : "—"}</td>
                <td>{(x.status === "failed" || x.status === "dead") && (
                  <Action label="Yeniden gönder" run={async () => { await ctx.api.post(`/api/webhooks/deliveries/${x.deliveryId}/redeliver${q(ctx.tq)}`); d.reload(); }} />
                )}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

// ---- Denetim kaydı ----

export function AuditTab({ ctx }: { ctx: Ctx }) {
  const [before, setBefore] = useState<number[]>([]);
  const cursor = before.length ? before[before.length - 1] : null;
  const a = useResource((s) => ctx.api.get<AuditEntry[]>(`/api/audit?limit=100${cursor ? `&before=${cursor}` : ""}${amp(ctx.tq)}`, s),
    [ctx.api, ctx.tq, cursor]);
  return (
    <section>
      <h2>Denetim kaydı</h2>
      <p className="note">Kim, ne zaman, ne yaptı. Silinemez; dışa aktarımlar, iptaller, yetki devirleri ve kullanıcı değişiklikleri burada.</p>
      <ErrorNote error={a.error} />
      <table>
        <thead><tr><th>Zaman</th><th>Kim</th><th>İşlem</th><th>Hedef</th><th>Ayrıntı</th><th>Adres</th></tr></thead>
        <tbody>
          {a.data?.length === 0 && <Empty cols={6} text="Kayıt yok" />}
          {a.data?.map((x) => (
            <tr key={x.id}>
              <td>{dateTime(x.at)}</td><td className="mono">{x.actor}</td><td>{x.action}</td>
              <td className="mono">{x.target ?? "—"}</td><td className="wrap">{x.detail ?? "—"}</td><td className="mono muted">{x.clientIp ?? "—"}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <div className="pager">
        <button className="btn" disabled={before.length === 0} onClick={() => setBefore(before.slice(0, -1))}>Daha yeni</button>
        <button className="btn" disabled={!a.data || a.data.length < 100} onClick={() => a.data && setBefore([...before, a.data[a.data.length - 1].id])}>Daha eski</button>
      </div>
    </section>
  );
}

// ---- Platform ----

export function PlatformTab({ ctx, tenants, reloadTenants }: { ctx: Ctx; tenants: Tenant[]; reloadTenants: () => void }) {
  const edges = useResource((s) => ctx.api.get<EdgeDevice[]>("/api/edges", s), [ctx.api]);
  const [tid, setTid] = useState("");
  const [tname, setTname] = useState("");
  const [edgeId, setEdgeId] = useState("");
  const [edgeTenant, setEdgeTenant] = useState("");
  const [edgeName, setEdgeName] = useState("");
  const [pem, setPem] = useState("");

  return (
    <>
      <section>
        <h2>Firmalar</h2>
        <table>
          <thead><tr><th>Kimlik</th><th>Ad</th><th>Oluşturuldu</th><th>Durum</th></tr></thead>
          <tbody>
            {tenants.length === 0 && <Empty cols={4} text="Firma yok" />}
            {tenants.map((t) => (
              <tr key={t.tenantId}><td className="mono">{t.tenantId}</td><td>{t.name}</td><td>{dateTime(t.createdAt)}</td><td>{t.disabled ? "Kapalı" : "Açık"}</td></tr>
            ))}
          </tbody>
        </table>
        <h3>Yeni firma</h3>
        <div className="form-grid">
          <Field label="Kimlik"><input value={tid} onChange={(e) => setTid(e.target.value)} placeholder="tuyap" /></Field>
          <Field label="Ad"><input value={tname} onChange={(e) => setTname(e.target.value)} /></Field>
        </div>
        <Action label="Oluştur" kind="primary" disabled={!tid.trim() || !tname.trim()} run={async () => {
          await ctx.api.post("/api/tenants", { tenantId: tid.trim(), name: tname.trim() });
          setTid(""); setTname("");
          reloadTenants();
          return "Oluşturuldu.";
        }} />
      </section>
      <section>
        <h2>Edge cihazları</h2>
        <ErrorNote error={edges.error} />
        <EdgeTable edges={edges.data ?? []} onRevoke={async (id) => { await ctx.api.post(`/api/edges/${enc(id)}/revoke`); edges.reload(); }} />
        <h3>Cihaz kaydet</h3>
        <p className="note">Sertifika <code>turnike-tool ca issue-edge</code> ile cihaz CA'sından üretilir; buraya sertifikanın PEM hâli yapıştırılır (özel anahtar değil). Sertifikasız kayıt yalnız geliştirme içindir.</p>
        <div className="form-grid">
          <Field label="Edge kimliği"><input value={edgeId} onChange={(e) => setEdgeId(e.target.value)} placeholder="edge-ifm-1" /></Field>
          <Field label="Firma">
            <select value={edgeTenant} onChange={(e) => setEdgeTenant(e.target.value)}>
              <option value="">Seçin…</option>
              {tenants.map((t) => <option key={t.tenantId} value={t.tenantId}>{t.tenantId}</option>)}
            </select>
          </Field>
          <Field label="Ad"><input value={edgeName} onChange={(e) => setEdgeName(e.target.value)} /></Field>
        </div>
        <Field label="Sertifika (PEM, isteğe bağlı)"><textarea rows={4} value={pem} onChange={(e) => setPem(e.target.value)} /></Field>
        <Action label="Kaydet" kind="primary" disabled={!edgeId.trim() || !edgeTenant} run={async () => {
          await ctx.api.post("/api/edges", { edgeId: edgeId.trim(), tenantId: edgeTenant, name: edgeName.trim() || null, certificatePem: pem.trim() || null });
          setEdgeId(""); setEdgeName(""); setPem("");
          edges.reload();
          return "Kaydedildi.";
        }} />
      </section>
    </>
  );
}

type RetentionView = {
  exhibitionId: string; purgeAfter: string | null; approvedBy: string | null; note: string | null; lastDay: string;
  purgedAt: string | null; purgedBy: string | null; counts: Record<string, number> | null;
};

/** KVKK saklama (Master 12.5): silme tarihi, onaylayan, tamamlanma kanıtı. */
function RetentionPanel({ ctx }: { ctx: Ctx }) {
  const r = useResource((s) => ctx.api.get<RetentionView>(`/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/retention`, s), [ctx.api, ctx.exhibition]);
  const [date, setDate] = useState("");
  const [approver, setApprover] = useState("");
  const [note, setNote] = useState("");
  const [confirmId, setConfirmId] = useState("");
  const v = r.data;
  return (
    <section>
      <h2>Kişisel veri saklama · {ctx.exhibition}</h2>
      <p className="note">
        Etkinlik bitince bilet kodları, referanslar ve kişiye bağlanabilecek hareket kayıtları silinir; kimliksiz kapanış raporu ve silme
        kanıtı kalır. Sabit yasal süre varsayılmaz: tarihi ve onaylayan kişiyi organizatörün veri sorumlusuyla belirleyin. Silme geri alınamaz.
      </p>
      <ErrorNote error={r.error} />
      {v && (
        <dl>
          <dt>Son etkinlik günü</dt><dd>{v.lastDay}</dd>
          <dt>Silme tarihi</dt><dd className={v.purgeAfter ? "" : "warn"}>{v.purgeAfter ?? "belirlenmedi (canlıya geçiş koşulu)"}</dd>
          {v.approvedBy && <><dt>Onaylayan</dt><dd>{v.approvedBy}{v.note ? ` · ${v.note}` : ""}</dd></>}
          {v.purgedAt && <><dt>Silindi</dt><dd>{dateTime(v.purgedAt)} · {v.purgedBy}</dd></>}
          {v.counts && <><dt>Kanıt</dt><dd>{Object.entries(v.counts).map(([k, n]) => `${k}: ${n}`).join(" · ")}</dd></>}
        </dl>
      )}
      {v && !v.purgedAt && ctx.isAdmin && (
        <>
          <div className="form-grid">
            <Field label="Silme tarihi" hint="Son günden sonra"><input type="date" value={date} onChange={(e) => setDate(e.target.value)} /></Field>
            <Field label="Onaylayan"><input value={approver} onChange={(e) => setApprover(e.target.value)} placeholder="Veri sorumlusu adı" /></Field>
            <Field label="Not"><input value={note} onChange={(e) => setNote(e.target.value)} placeholder="Dayanak, sözleşme maddesi" /></Field>
          </div>
          <Action label="Kaydet" kind="primary" disabled={!date || !approver.trim()} run={async () => {
            await ctx.api.put(`/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/retention`, { purgeAfter: date, approvedBy: approver, note: note || null });
            r.reload();
          }} />
          <h3>Şimdi sil</h3>
          <p className="note">Yalnız etkinlik bittikten sonra. Onay için etkinlik kimliğini yazın.</p>
          <div className="ops">
            <input value={confirmId} onChange={(e) => setConfirmId(e.target.value)} placeholder={ctx.exhibition} />
            <Action label="Kişisel veriyi sil" kind="danger" disabled={confirmId !== ctx.exhibition} confirm="Geri alınamaz."
              run={async () => { await ctx.api.post(`/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/purge`, { confirm: confirmId }); r.reload(); }} />
          </div>
        </>
      )}
    </section>
  );
}

// ---- İmzalı QR (Master 12.4) ----

const keyStatusLabel: Record<string, string> = { active: "Etkin", retired: "Emekli", revoked: "İptal" };

function SigningKeys({ ctx }: { ctx: Ctx }) {
  const keys = useResource((s) => ctx.api.get<SigningKey[]>(`/api/signing-keys${q(ctx.tq)}`, s), [ctx.api, ctx.tq]);
  const [ticketId, setTicketId] = useState("");
  const [revokePrevious, setRevokePrevious] = useState(true);
  const [issued, setIssued] = useState<SignedCodeResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const signing = keys.data?.find((k) => k.signing);

  return (
    <section>
      <h2>İmzalı QR anahtarları</h2>
      <p className="note">
        İmzalı QR'ı kutu listede görmeden, internetsiz doğrular. Özel anahtar yalnız bulutta durur; kutulara açık anahtar
        listeyle gider. Anahtar değiştirirken önce yeni anahtarı oluşturun, kutuların yeni listeyi aldığını Saha sekmesinde
        görün, sonra "Üretime al" deyin. Eski anahtarla basılmış kodlar geçmeye devam eder. Anahtar sızarsa "İptal": o
        anahtarla imzalı hiçbir kod geçmez.
      </p>
      <ErrorNote error={keys.error} />
      <table>
        <thead><tr><th>Anahtar</th><th>Veren</th><th>Kapsam</th><th>Durum</th><th></th></tr></thead>
        <tbody>
          {keys.data?.length === 0 && <Empty cols={5} text="Henüz anahtar yok" />}
          {keys.data?.map((k) => (
            <tr key={k.kid}>
              <td><span className="mono">{k.kid}</span><div className="muted">{dateTime(k.createdAt)}{k.note && ` · ${k.note}`}</div></td>
              <td>{k.issuer}<div className="muted">{k.cloudHeld ? "bulut üretir" : "bağımsız üretici"}</div></td>
              <td>
                {k.gateGroups.length ? k.gateGroups.join(", ") : "tüm kapılar"} · {k.days.length ? k.days.join(", ") : "tüm günler"}
                {k.notAfter && <div className="muted">{dateTime(k.notAfter)} tarihine kadar</div>}
              </td>
              <td className={k.status === "revoked" ? "bad" : ""}>{keyStatusLabel[k.status] ?? k.status}{k.signing && " · üretimde"}</td>
              <td className="row-actions">
                {k.status === "active" && k.cloudHeld && !k.signing && (
                  <Action label="Üretime al" confirm="Yeni kodlar bu anahtarla imzalanacak; önceki anahtar emekli olur." run={async () => {
                    await ctx.api.post(`/api/signing-keys/${enc(k.kid)}/use${q(ctx.tq)}`);
                    keys.reload();
                  }} />
                )}
                {k.status === "active" && !k.signing && (
                  <Action label="Emekli et" run={async () => {
                    await ctx.api.post(`/api/signing-keys/${enc(k.kid)}/retire${q(ctx.tq)}`);
                    keys.reload();
                  }} />
                )}
                {k.status !== "revoked" && (
                  <Action label="İptal" kind="danger" confirm="Bu anahtarla imzalı bütün kodlar kapıda reddedilecek. Geri alınamaz." run={async () => {
                    await ctx.api.post(`/api/signing-keys/${enc(k.kid)}/revoke${q(ctx.tq)}`);
                    keys.reload();
                  }} />
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <div className="row-actions">
        <Action label="Yeni anahtar oluştur" kind="primary" run={async () => {
          await ctx.api.post(`/api/signing-keys${q(ctx.tq)}`, { gateGroups: null, days: null, notAfter: null, note: null });
          keys.reload();
          return "Anahtar oluşturuldu ve kutulara dağıtılıyor.";
        }} />
      </div>

      {ctx.canOperate && ctx.exhibition && (
        <>
          <h3>Bilete imzalı QR üret ({ctx.exhibition})</h3>
          {!signing && <p className="muted">Üretimde anahtar yok; önce anahtar oluşturun.</p>}
          <div className="form-grid">
            <Field label="Bilet kimliği"><input value={ticketId} onChange={(e) => setTicketId(e.target.value)} /></Field>
            <label className="check">
              <input type="checkbox" checked={revokePrevious} onChange={(e) => setRevokePrevious(e.target.checked)} />
              Bu biletin önceki imzalı kodları geçersiz olsun (yeniden basım)
            </label>
            <Action label="Üret" kind="primary" disabled={!signing || ticketId.trim() === ""} run={async () => {
              setError(null);
              try {
                const r = await ctx.api.post<SignedCodeResult>(
                  `/api/exhibitions/${enc(ctx.exhibition)}/tickets/${enc(ticketId.trim())}/signed-code`, { revokePrevious, validUntil: null });
                setIssued(r);
              } catch (e) {
                setError(e instanceof Error ? e.message : String(e));
              }
            }} />
          </div>
          <ErrorNote error={error} />
          {issued && (
            <Secret title={`${issued.ticketId} için imzalı kod (${dateTime(issued.expiresAt)} tarihine kadar)`} value={issued.code}
              note={issued.revokedPrevious.length > 0
                ? `${issued.revokedPrevious.length} eski kod iptal edildi; kutulara yeni listeyle ulaşır. Bu metni baskı sistemi QR'a çevirir.`
                : "Bu metni baskı sistemi QR'a çevirir. Kod kişisel veri taşımaz."} />
          )}
        </>
      )}
    </section>
  );
}
