// Bulut paneli: firma kullanıcısı girişi, etkinlik seçimi, canlı özet ve yönetim ekranları.
import { useCallback, useEffect, useMemo, useState } from "react";
import { Api, atLeast, loadSession, saveSession, type Session } from "../api";
import { Login } from "../Login";
import { liveLabel, useLive, type LiveChange } from "../live";
import type { AuthorityView, CloudSummary, Distribution, Exhibition, ExhibitionReport, Me, ReviewItem, Tenant } from "../types";
import { ago, directionLabel, reasonLabel, reviewKindLabel, roleLabel, time, verdictLabel } from "../labels";
import { Action, Counts, Decisions, Empty, ErrorNote, Field, Freshness, dateTime, useNow, useResource } from "../ui";
import { ListTab } from "./Imports";
import { AuditTab, ExhibitionsTab, IntegrationsTab, PlatformTab, UsersTab } from "./Admin";
import { enc, type Ctx, type Revisions } from "./ctx";
import { ChecklistTab } from "./Checklist";
import { AlarmBanner, AlarmsTab, EdgeHealthTable, useOpenAlarms } from "./Alarms";

type Tab = "overview" | "alarms" | "list" | "reviews" | "field" | "checklist" | "report" | "exhibitions" | "integrations" | "users" | "audit" | "platform";

const tabs: { id: Tab; label: string; need: string; needsExhibition: boolean }[] = [
  { id: "overview", label: "Genel bakış", need: "viewer", needsExhibition: true },
  { id: "alarms", label: "Alarmlar", need: "viewer", needsExhibition: false },
  { id: "list", label: "Liste ve biletler", need: "viewer", needsExhibition: true },
  { id: "reviews", label: "İnceleme", need: "viewer", needsExhibition: true },
  { id: "field", label: "Saha ve yetki", need: "viewer", needsExhibition: true },
  { id: "checklist", label: "Kontrol listesi", need: "viewer", needsExhibition: true },
  { id: "report", label: "Rapor", need: "viewer", needsExhibition: true },
  { id: "exhibitions", label: "Etkinlikler", need: "viewer", needsExhibition: false },
  { id: "integrations", label: "Entegrasyon", need: "tenant_admin", needsExhibition: false },
  { id: "users", label: "Kullanıcılar", need: "tenant_admin", needsExhibition: false },
  { id: "audit", label: "Denetim kaydı", need: "tenant_admin", needsExhibition: false },
  { id: "platform", label: "Platform", need: "platform_admin", needsExhibition: false },
];

const zero: Revisions = { events: 0, list: 0, tickets: 0, reviews: 0, authority: 0, alarms: 0 };

export function CloudApp({ base }: { base: string }) {
  const scope = `cloud:${base}`;
  const [session, setSession] = useState<Session | null>(() => loadSession(scope));
  const logout = useCallback(() => { saveSession(scope, null); setSession(null); }, [scope]);
  const api = useMemo(() => new Api(base, session?.token ?? null, logout), [base, session, logout]);

  if (!session) {
    return <Login base={base} title="Bulut paneli girişi" note="Firma hesabınızla giriş yapın." onLogin={(s) => { saveSession(scope, s); setSession(s); }} />;
  }
  return <Shell api={api} session={session} logout={logout} />;
}

function Shell({ api, session, logout }: { api: Api; session: Session; logout: () => void }) {
  const me = useResource((s) => api.get<Me>("/api/auth/me", s), [api]);
  const isPlatform = session.role === "platform_admin";
  const tenants = useResource(isPlatform ? (s) => api.get<Tenant[]>("/api/tenants", s) : null, [api, isPlatform]);
  const [tenant, setTenant] = useState<string | null>(() => isPlatform ? localStorage.getItem("cloud.tenant") : session.tenantId);
  const tq = isPlatform && tenant ? `tenantId=${enc(tenant)}` : "";
  const [exRev, setExRev] = useState(0);
  const exhibitions = useResource(
    !isPlatform || tenant ? (s) => api.get<Exhibition[]>(`/api/exhibitions?${tq}`, s) : null, [api, tq, exRev]);
  const [exhibition, setExhibition] = useState<string>(() => localStorage.getItem("cloud.exhibition") ?? "");
  const [tab, setTab] = useState<Tab>(() => (localStorage.getItem("cloud.tab") as Tab) ?? "overview");
  const [rev, setRev] = useState<Revisions>(zero);

  // Seçili etkinlik listede yoksa ilkine geç.
  useEffect(() => {
    const list = exhibitions.data;
    if (list && list.length > 0 && !list.some((e) => e.exhibitionId === exhibition)) choose(list[0].exhibitionId);
  }, [exhibitions.data]);

  const choose = (id: string) => { localStorage.setItem("cloud.exhibition", id); setExhibition(id); setRev(zero); };
  const chooseTab = (t: Tab) => { localStorage.setItem("cloud.tab", t); setTab(t); };
  const chooseTenant = (t: string) => { localStorage.setItem("cloud.tenant", t); setTenant(t); setExhibition(""); };

  const onChange = useCallback((c: LiveChange) => {
    setRev((r) => {
      const n = { ...r };
      const all = c.kinds.includes("*");
      for (const k of Object.keys(n) as (keyof Revisions)[]) if (all || c.kinds.includes(k)) n[k]++;
      return n;
    });
  }, []);
  const live = useLive(api, exhibition || null, onChange);

  if (!me.data) {
    return <><ErrorNote error={me.error} />{me.error && <button className="btn" onClick={logout}>Yeniden giriş</button>}</>;
  }

  const ctx: Ctx = {
    api, me: me.data, tq, tenant, exhibition, rev,
    canOperate: atLeast(me.data.role, "operator"),
    isAdmin: atLeast(me.data.role, "tenant_admin"),
    refresh: () => setRev((r) => ({ ...r, list: r.list + 1, events: r.events + 1 })),
  };
  return <Body ctx={ctx} tab={tab} chooseTab={chooseTab} live={live} isPlatform={isPlatform} tenant={tenant} tenants={tenants.data ?? []}
    reloadTenants={tenants.reload} chooseTenant={chooseTenant} exhibitions={exhibitions} choose={choose} setExRev={setExRev} logout={logout} />;
}

function Body({ ctx, tab, chooseTab, live, isPlatform, tenant, tenants, reloadTenants, chooseTenant, exhibitions, choose, setExRev, logout }: {
  ctx: Ctx; tab: Tab; chooseTab: (t: Tab) => void; live: ReturnType<typeof useLive>; isPlatform: boolean; tenant: string | null;
  tenants: Tenant[]; reloadTenants: () => void; chooseTenant: (t: string) => void;
  exhibitions: { data: Exhibition[] | null; error: string | null }; choose: (id: string) => void;
  setExRev: (f: (r: number) => number) => void; logout: () => void;
}) {
  const { api, exhibition } = ctx;
  const me = { data: ctx.me };
  const tenantsData = { data: tenants, reload: reloadTenants };
  const alarms = useOpenAlarms(ctx);
  const visible = tabs.filter((t) => atLeast(me.data!.role, t.need));
  const current = visible.find((t) => t.id === tab) ?? visible[0];
  const noExhibition = current.needsExhibition && !exhibition;

  return (
    <>
      <div className="userbar">
        <strong>{me.data.username}</strong> · {roleLabel[me.data.role] ?? me.data.role}
        {me.data.tenantId && <> · {me.data.tenantId}</>}
        <button className="link" onClick={async () => { await api.post("/api/auth/logout").catch(() => {}); logout(); }}>Çıkış</button>
      </div>
      <div className="toolbar">
        {isPlatform && (
          <Field label="Firma">
            <select value={tenant ?? ""} onChange={(e) => chooseTenant(e.target.value)}>
              <option value="">Seçin…</option>
              {tenantsData.data.map((t) => <option key={t.tenantId} value={t.tenantId}>{t.name} ({t.tenantId})</option>)}
            </select>
          </Field>
        )}
        <Field label="Etkinlik">
          <select value={exhibition} onChange={(e) => choose(e.target.value)} disabled={!exhibitions.data?.length}>
            {!exhibitions.data?.length && <option value="">Etkinlik yok</option>}
            {exhibitions.data?.map((e) => <option key={e.exhibitionId} value={e.exhibitionId}>{e.name} ({e.exhibitionId})</option>)}
          </select>
        </Field>
        <span className={`live-dot ${live}`} title={liveLabel[live]}>{liveLabel[live]}</span>
      </div>
      <nav className="tabs">
        {visible.map((t) => (
          <button key={t.id} className={t.id === current.id ? "on" : ""} onClick={() => chooseTab(t.id)}>{t.label}</button>
        ))}
      </nav>
      <ErrorNote error={exhibitions.error} />
      {current.id !== "alarms" && <AlarmBanner alarms={alarms.data} onOpen={() => chooseTab("alarms")} />}
      {noExhibition && <section><p className="muted">Önce bir etkinlik seçin veya oluşturun (Etkinlikler).</p></section>}
      {!noExhibition && current.id === "overview" && <Overview ctx={ctx} live={live === "live"} />}
      {current.id === "alarms" && <AlarmsTab ctx={ctx} open={alarms} />}
      {!noExhibition && current.id === "list" && <ListTab ctx={ctx} />}
      {!noExhibition && current.id === "reviews" && <Reviews ctx={ctx} />}
      {!noExhibition && current.id === "field" && <FieldTab ctx={ctx} />}
      {!noExhibition && current.id === "checklist" && <ChecklistTab ctx={ctx} />}
      {!noExhibition && current.id === "report" && <Report ctx={ctx} />}
      {current.id === "exhibitions" && <ExhibitionsTab ctx={ctx} exhibitions={exhibitions.data ?? []} onCreated={(id) => { setExRev((r) => r + 1); choose(id); }} />}
      {current.id === "integrations" && <IntegrationsTab ctx={ctx} exhibitions={exhibitions.data ?? []} />}
      {current.id === "users" && <UsersTab ctx={ctx} />}
      {current.id === "audit" && <AuditTab ctx={ctx} />}
      {current.id === "platform" && <PlatformTab ctx={ctx} tenants={tenantsData.data} reloadTenants={tenantsData.reload} />}
    </>
  );
}

function Overview({ ctx, live }: { ctx: Ctx; live: boolean }) {
  const now = useNow();
  // Canlı bağlantı varken yoklama seyrek (kaçan bildirime karşı), yokken sık.
  const interval = live ? 30_000 : 5_000;
  const s = useResource((sig) => ctx.api.get<CloudSummary>(`/api/exhibitions/${enc(ctx.exhibition)}/summary`, sig),
    [ctx.api, ctx.exhibition, ctx.rev.events, ctx.rev.list, ctx.rev.tickets], interval);
  return (
    <>
      <Freshness okAt={s.okAt} error={s.error} now={now} staleAfterMs={interval * 3} live={live ? "Canlı" : "Yoklama"} />
      {s.data && (
        <>
          <div className="banner info">
            <strong>{s.data.exhibitionId}</strong>
            <span>
              Liste sürümü {s.data.listVersion} · {s.data.tickets.toLocaleString("tr-TR")} bilet ({s.data.kioskTickets} kiosk, {s.data.revokedTickets} iptal)
            </span>
            <div>Bulut görünümü sahadan ulaşan olaylarla sınırlıdır. Saha bağlantısı kesikse sayılar geride kalır.</div>
          </div>
          <section>
            <h2>Saha bağlantıları</h2>
            <table>
              <thead><tr><th>Edge</th><th>Son temas</th><th>Son olay zamanı</th><th className="num">Kesintisiz sıra</th><th className="num">En yüksek sıra</th><th>Durum</th></tr></thead>
              <tbody>
                {s.data.edges.length === 0 && <Empty cols={6} text="Henüz sahadan veri yok" />}
                {s.data.edges.map((e) => {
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
          <Counts {...s.data} />
          <Decisions rows={s.data.decisions} />
        </>
      )}
    </>
  );
}

function Reviews({ ctx }: { ctx: Ctx }) {
  const [open, setOpen] = useState(true);
  const r = useResource((s) => ctx.api.get<ReviewItem[]>(`/api/exhibitions/${enc(ctx.exhibition)}/reviews?open=${open}`, s),
    [ctx.api, ctx.exhibition, open, ctx.rev.reviews]);
  return (
    <section>
      <h2>İnceleme kayıtları</h2>
      <p className="note">Sistem kendi başına karar veremediği durumları buraya yazar (örneğin iki kutunun aynı anda yetki iddia etmesi). Kayıt kapatılmadan rapor kesin sayılmaz.</p>
      <label className="check"><input type="checkbox" checked={!open} onChange={(e) => setOpen(!e.target.checked)} /> Kapatılmışları da göster</label>
      <ErrorNote error={r.error} />
      <table>
        <thead><tr><th>Zaman</th><th>Tür</th><th>Ayrıntı</th><th>Durum</th><th></th></tr></thead>
        <tbody>
          {r.data?.length === 0 && <Empty cols={5} text="Açık inceleme yok" />}
          {r.data?.map((x) => (
            <tr key={x.id}>
              <td>{dateTime(x.createdAt)}</td>
              <td>{reviewKindLabel[x.kind] ?? x.kind}{x.ref && <div className="muted mono">{x.ref}</div>}</td>
              <td>{x.detail}</td>
              <td>{x.resolvedAt ? `Kapatıldı · ${x.resolvedBy} · ${dateTime(x.resolvedAt)}` : <span className="warn">Açık</span>}</td>
              <td>
                {!x.resolvedAt && ctx.canOperate && (
                  <Action label="Kapat" confirm="İncelendi mi?" run={async () => {
                    await ctx.api.post(`/api/exhibitions/${enc(ctx.exhibition)}/reviews/${x.id}/resolve`);
                    r.reload();
                  }} />
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  );
}

type Telemetry = {
  mqtt: { enabled: boolean; connected: boolean; rejected: number };
  edges: { edgeId: string; online: boolean | null; receivedAt: string | null;
    telemetry: { ready: boolean; listVersion: number; outboxPending: number; latencyP95Ms: number } | null }[];
};

function FieldTab({ ctx }: { ctx: Ctx }) {
  const now = useNow(5000);
  const d = useResource((s) => ctx.api.get<Distribution>(`/api/exhibitions/${enc(ctx.exhibition)}/distribution`, s),
    [ctx.api, ctx.exhibition, ctx.rev.list, ctx.rev.events], 15_000);
  const a = useResource((s) => ctx.api.get<AuthorityView>(`/api/exhibitions/${enc(ctx.exhibition)}/authority`, s),
    [ctx.api, ctx.exhibition, ctx.rev.authority]);
  const [edgeId, setEdgeId] = useState("");
  const [reason, setReason] = useState("");
  const tel = useResource((s) => ctx.api.get<Telemetry>(`/api/telemetry${ctx.tq ? `?${ctx.tq}` : ""}`, s), [ctx.api, ctx.tq], 10_000);

  return (
    <>
      <EdgeHealthTable ctx={ctx} />
      {tel.data?.mqtt.enabled && (
        <section>
          <h2>Kutu telemetrisi (MQTT)</h2>
          <p className="note">Kutuların düzenli sağlık özeti. Asıl veri HTTPS ile gelir; bu tablo yalnız hızlı bakış içindir.</p>
          {!tel.data.mqtt.connected && <p className="warn">Bulut MQTT aracısına bağlı değil.</p>}
          <table>
            <thead><tr><th>Edge</th><th>Durum</th><th>Son telemetri</th><th>Girişe hazır</th><th className="num">Liste</th><th className="num">Bekleyen olay</th><th className="num">p95</th></tr></thead>
            <tbody>
              {tel.data.edges.length === 0 && <Empty cols={7} text="Henüz telemetri yok" />}
              {tel.data.edges.map((e) => (
                <tr key={e.edgeId}>
                  <td><strong>{e.edgeId}</strong></td>
                  <td className={e.online ? "ok-text" : "bad"}>{e.online === null ? "—" : e.online ? "Çevrimiçi" : "Çevrimdışı"}</td>
                  <td>{ago(e.receivedAt, now)}</td>
                  <td className={e.telemetry && !e.telemetry.ready ? "bad" : ""}>{e.telemetry ? (e.telemetry.ready ? "Evet" : "Hayır") : "—"}</td>
                  <td className="num">{e.telemetry?.listVersion ?? "—"}</td>
                  <td className="num">{e.telemetry?.outboxPending ?? "—"}</td>
                  <td className="num">{e.telemetry ? `${e.telemetry.latencyP95Ms} ms` : "—"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      )}
      <section>
        <h2>Liste dağıtımı</h2>
        <ErrorNote error={d.error} />
        {d.data && (
          <>
            <dl>
              <dt>Yayımlanan sürüm</dt><dd>{d.data.publishedVersion} · {dateTime(d.data.publishedAt)}</dd>
              <dt>Bilet</dt><dd>{d.data.ticketCount.toLocaleString("tr-TR")}</dd>
              {d.data.publishPendingSince && <><dt>Yayın bekleyen API değişikliği</dt><dd className="warn">{ago(d.data.publishPendingSince, now)}</dd></>}
            </dl>
            <table>
              <thead><tr><th>Edge</th><th className="num">İndirilen</th><th className="num">Uygulanan</th><th>Son temas</th><th>Durum</th></tr></thead>
              <tbody>
                {d.data.edges.length === 0 && <Empty cols={5} text="Henüz liste çeken kutu yok" />}
                {d.data.edges.map((e) => (
                  <tr key={e.edgeId}>
                    <td><strong>{e.edgeId}</strong></td>
                    <td className="num">{e.downloadedVersion}</td>
                    <td className="num">{e.appliedVersion}</td>
                    <td>{ago(e.lastContact, now)}</td>
                    <td className={e.upToDate ? "ok-text" : "warn"}>{e.upToDate ? "Güncel" : "Geride"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </>
        )}
      </section>
      <section>
        <h2>Karar yetkisi</h2>
        <p className="note">
          Bir etkinlikte girişe yalnız bir kutu karar verir. Planlı değişimde yetki yeni kutuya geçer; eski kutu bir sonraki eşitlemede
          girişleri durdurur (çıkışlar her zaman açık). İnternet yokken devralma sahada araçla yapılır.
        </p>
        <ErrorNote error={a.error} />
        {a.data?.current
          ? <p><strong>{a.data.current.holderEdgeId}</strong> · dönem {a.data.current.epoch} · {dateTime(a.data.current.since)} · {verdictLabel[a.data.current.verdict] ?? a.data.current.verdict}</p>
          : a.data && <p className="muted">Henüz yetki atanmadı; ilk bağlanan kutu yetkiyi alır.</p>}
        {ctx.canOperate && (
          <div className="ops">
            <Field label="Yeni yetkili Edge"><input value={edgeId} onChange={(e) => setEdgeId(e.target.value)} placeholder="edge-2" /></Field>
            <Field label="Gerekçe"><input value={reason} onChange={(e) => setReason(e.target.value)} placeholder="Planlı değişim" /></Field>
            <Action label="Yetkiyi devret" kind="danger" disabled={!edgeId.trim() || !reason.trim()}
              confirm="Eski kutu girişleri durduracak." run={async () => {
                await ctx.api.post(`/api/exhibitions/${enc(ctx.exhibition)}/authority`, { edgeId: edgeId.trim(), reason: reason.trim() });
                a.reload();
                return "Yetki devredildi.";
              }} />
          </div>
        )}
        {a.data && a.data.history.length > 0 && (
          <table>
            <thead><tr><th>Dönem</th><th>Edge</th><th>Başlangıç</th><th>Kaynak</th><th>Kim</th><th>Gerekçe</th></tr></thead>
            <tbody>
              {a.data.history.map((h) => (
                <tr key={h.epoch + h.edgeId}>
                  <td className="num">{h.epoch}</td><td>{h.edgeId}</td><td>{dateTime(h.since)}</td><td>{h.source}</td><td>{h.actor}</td><td>{h.reason ?? "—"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </>
  );
}

function Report({ ctx }: { ctx: Ctx }) {
  const r = useResource((s) => ctx.api.get<ExhibitionReport>(`/api/exhibitions/${enc(ctx.exhibition)}/report`, s),
    [ctx.api, ctx.exhibition, ctx.rev.events]);
  const [day, setDay] = useState("");
  const days = [...new Set(r.data?.lanes.map((l) => l.day) ?? [])];
  const lanes = r.data?.lanes.filter((l) => !day || l.day === day) ?? [];
  const reasons = new Map<string, number>();
  for (const l of lanes) for (const [k, v] of Object.entries(l.denyReasons)) reasons.set(k, (reasons.get(k) ?? 0) + v);

  return (
    <>
      <section>
        <h2>Kapanış raporu</h2>
        <p className="note">
          Rapor buluta ulaşan olaylardan üretilir; gün, etkinliğin saat dilimine göredir. Eksik sıra aralığı varsa rapor kesin değildir.
          Doğrulanmış (sensör) ve tahmini sayılar ayrı tutulur.
        </p>
        <div className="ops">
          {ctx.canOperate && <>
            <Action label="Raporu Excel indir" run={() => ctx.api.download(`/api/exhibitions/${enc(ctx.exhibition)}/exports/report.xlsx`, "rapor.xlsx")} />
            <Action label="Tüm geçişleri Excel indir" run={() => ctx.api.download(`/api/exhibitions/${enc(ctx.exhibition)}/exports/passes.xlsx`, "gecisler.xlsx")} />
            <span className="muted">İndirmeler denetim kaydına yazılır.</span>
          </>}
          {!ctx.canOperate && <span className="muted">Toplu dışa aktarım saha sorumlusu ve üstü içindir.</span>}
        </div>
        <ErrorNote error={r.error} />
        {r.data && r.data.gaps.length > 0 && (
          <div className="banner down">
            <strong>Rapor kesin değil</strong>
            {r.data.gaps.map((g) => <span key={g.edgeId + g.epoch}>{g.edgeId} (dönem {g.epoch}): {g.contiguousSeq}. olaydan sonra eksik var, en yüksek {g.maxSeq}</span>)}
          </div>
        )}
      </section>
      {r.data && (
        <>
          <section>
            <h2>Hat bazında</h2>
            <Field label="Gün">
              <select value={day} onChange={(e) => setDay(e.target.value)}>
                <option value="">Tüm günler</option>
                {days.map((d) => <option key={d} value={d}>{d}</option>)}
              </select>
            </Field>
            <div className="scroll">
              <table>
                <thead><tr><th>Gün</th><th>Hat</th><th>Yön</th><th className="num">Karar</th><th className="num">İzin</th><th className="num">Ret</th><th className="num">İnceleme</th><th className="num">Tekil bilet</th><th className="num">Doğrulanmış geçiş</th><th className="num">Kimliksiz</th><th className="num">Eşleşmeyen</th></tr></thead>
                <tbody>
                  {lanes.length === 0 && <Empty cols={11} text="Henüz veri yok" />}
                  {lanes.map((l) => (
                    <tr key={l.day + l.laneId + l.direction}>
                      <td>{l.day}</td><td><strong>{l.laneId}</strong></td><td>{directionLabel[l.direction] ?? l.direction}</td>
                      <td className="num">{l.decisions}</td><td className="num">{l.allowed}</td><td className="num">{l.denied}</td><td className="num">{l.review}</td>
                      <td className="num">{l.uniqueTicketsAllowed}</td><td className="num">{l.verifiedPassages}</td><td className="num">{l.anonymousPassages}</td><td className="num">{l.unmatchedPassages}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </section>
          <section>
            <h2>Ret gerekçeleri</h2>
            <table>
              <thead><tr><th>Gerekçe</th><th className="num">Adet</th></tr></thead>
              <tbody>
                {reasons.size === 0 && <Empty cols={2} text="Ret yok" />}
                {[...reasons.entries()].sort((a, b) => b[1] - a[1]).map(([k, v]) => (
                  <tr key={k}><td>{reasonLabel[k] ?? k}</td><td className="num">{v.toLocaleString("tr-TR")}</td></tr>
                ))}
              </tbody>
            </table>
          </section>
        </>
      )}
    </>
  );
}
