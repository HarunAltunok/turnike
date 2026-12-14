// Liste yükleme (önce kontrol, sonra onay) ve bilet arama / iptal.
import { useState } from "react";
import type { ImportIssue, ImportResult, TicketPage } from "../types";
import { sourceLabel, ticketStatusLabel } from "../labels";
import { Action, Empty, ErrorNote, Field, useResource } from "../ui";
import type { Ctx } from "./ctx";

export function IssueList({ issues }: { issues: ImportIssue[] }) {
  if (issues.length === 0) return <p className="ok-text">Sorun bulunmadı.</p>;
  const errors = issues.filter((i) => i.severity === "Error").length;
  return (
    <>
      <p className={errors > 0 ? "bad" : "warn"}>
        {errors > 0 ? `${errors} kritik hata: liste bu haliyle yayımlanamaz.` : `${issues.length} uyarı: yayımlanabilir, kontrol edin.`}
      </p>
      <div className="scroll">
        <table>
          <thead><tr><th className="num">Satır</th><th>Düzey</th><th>Kod</th><th>Açıklama</th></tr></thead>
          <tbody>
            {issues.slice(0, 500).map((i, n) => (
              <tr key={n}>
                <td className="num">{i.line > 0 ? i.line : "—"}</td>
                <td className={i.severity === "Error" ? "bad" : "warn"}>{i.severity === "Error" ? "Hata" : "Uyarı"}</td>
                <td className="mono">{i.code}</td>
                <td>{i.message}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {issues.length > 500 && <p className="muted">İlk 500 sorun gösteriliyor ({issues.length} toplam).</p>}
    </>
  );
}

export function ListTab({ ctx }: { ctx: Ctx }) {
  return (
    <>
      {ctx.canOperate && <Upload ctx={ctx} />}
      <Tickets ctx={ctx} />
    </>
  );
}

function Upload({ ctx }: { ctx: Ctx }) {
  const [file, setFile] = useState<File | null>(null);
  const [revokeMissing, setRevokeMissing] = useState(false);
  const [preview, setPreview] = useState<ImportResult | null>(null);
  const [done, setDone] = useState<ImportResult | null>(null);

  const path = (dry: boolean) =>
    `/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/imports?dryRun=${dry}&revokeMissing=${revokeMissing}`;

  return (
    <section>
      <h2>Liste yükle (CSV veya Excel)</h2>
      <p className="note">
        Dosya önce kontrol edilir, hiçbir şey değişmez. Onaylayınca yeni liste sürümü yayımlanır ve sahadaki kutular bir sonraki
        eşitlemede alır. Dosyada olmayan biletler varsayılan olarak korunur; iptal edilmeleri için kutuyu işaretleyin.
      </p>
      <div className="ops">
        <input type="file" accept=".csv,.txt,.xlsx" onChange={(e) => { setFile(e.target.files?.[0] ?? null); setPreview(null); setDone(null); }} />
        <label className="check">
          <input type="checkbox" checked={revokeMissing} onChange={(e) => { setRevokeMissing(e.target.checked); setPreview(null); }} />
          Dosyada olmayan biletleri iptal et
        </label>
        <Action label="Kontrol et" disabled={!file} run={async () => {
          setDone(null);
          const r = await ctx.api.post<ImportResult>(path(true), file!);
          setPreview(r);
        }} />
        <Action label="Onayla ve yayımla" kind="primary"
          disabled={!file || !preview || preview.issues.some((i) => i.severity === "Error") || preview.duplicateFile}
          confirm={preview && preview.revokedMissing > 0 ? `${preview.revokedMissing} bilet iptal edilecek.` : "Yeni sürüm yayımlanacak."}
          run={async () => {
            const r = await ctx.api.post<ImportResult>(path(false), file!);
            setDone(r);
            setPreview(null);
            ctx.refresh();
            return r.applied ? (r.version ? `Sürüm ${r.version} yayımlandı.` : "Değişiklik yok, yeni sürüm gerekmedi.") : "Yayımlanmadı.";
          }} />
      </div>
      {preview && <ImportSummary r={preview} dry />}
      {done && <ImportSummary r={done} dry={false} />}
    </section>
  );
}

function ImportSummary({ r, dry }: { r: ImportResult; dry: boolean }) {
  return (
    <div className="import-summary">
      {r.duplicateFile && <p className="warn">Bu dosya daha önce yüklenmiş; yeni sürüm oluşmaz.</p>}
      <dl>
        <dt>Veri satırı</dt><dd>{r.dataLines.toLocaleString("tr-TR")}</dd>
        <dt>{dry ? "Eklenecek" : "Eklenen"}</dt><dd>{r.added}</dd>
        <dt>{dry ? "Değişecek" : "Değişen"}</dt><dd>{r.updated}</dd>
        <dt>Aynı</dt><dd>{r.unchanged}</dd>
        <dt>Dosyada olmayan</dt><dd>{r.missing}</dd>
        <dt>{dry ? "İptal edilecek" : "İptal edilen"}</dt><dd className={r.revokedMissing > 0 ? "warn" : ""}>{r.revokedMissing}</dd>
      </dl>
      <IssueList issues={r.issues} />
    </div>
  );
}

function Tickets({ ctx }: { ctx: Ctx }) {
  const [q, setQ] = useState("");
  const [query, setQuery] = useState("");
  const [status, setStatus] = useState("");
  const [offset, setOffset] = useState(0);
  const pageSize = 50;
  const tickets = useResource(
    (s) => ctx.api.get<TicketPage>(
      `/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/tickets?q=${encodeURIComponent(query)}&status=${status}&limit=${pageSize}&offset=${offset}`, s),
    [ctx.api, ctx.exhibition, query, status, offset, ctx.rev.list],
  );

  return (
    <section>
      <h2>Biletler {tickets.data && <span className="muted">({tickets.data.total.toLocaleString("tr-TR")})</span>}</h2>
      <p className="note">QR kodları gösterilmez. Kodun tamamını yazarak da arayabilirsiniz (görevli masası).</p>
      <form className="ops" onSubmit={(e) => { e.preventDefault(); setOffset(0); setQuery(q.trim()); }}>
        <Field label="Ara (referans, bilet kimliği veya kodun tamamı)">
          <input value={q} onChange={(e) => setQ(e.target.value)} />
        </Field>
        <Field label="Durum">
          <select value={status} onChange={(e) => { setOffset(0); setStatus(e.target.value); }}>
            <option value="">Tümü</option>
            <option value="Active">Geçerli</option>
            <option value="Revoked">İptal</option>
          </select>
        </Field>
        <button className="btn">Ara</button>
      </form>
      <ErrorNote error={tickets.error} />
      <table>
        <thead><tr><th>Referans</th><th>Kod</th><th>Durum</th><th>Kaynak</th><th>Günler</th><th>Kapı grubu</th><th></th></tr></thead>
        <tbody>
          {tickets.data?.items.length === 0 && <Empty cols={7} text="Sonuç yok" />}
          {tickets.data?.items.map((t) => (
            <tr key={t.ticketId}>
              <td className="mono" title={t.ticketId}>{t.externalRef ?? t.sourceRef ?? t.ticketId}</td>
              <td className="mono muted">{t.codeHint}</td>
              <td className={t.status === "Revoked" ? "bad" : ""}>{ticketStatusLabel[t.status] ?? t.status}</td>
              <td>{sourceLabel[t.source] ?? t.source}</td>
              <td>{t.validDays.length === 0 ? "Tüm günler" : t.validDays.join(", ")}</td>
              <td>{t.gateGroups.length === 0 ? "Tümü" : t.gateGroups.join(", ")}</td>
              <td>
                {ctx.canOperate && t.status === "Active" && t.source !== "Api" && (
                  <Action label="İptal et" kind="danger" confirm="Bilet iptal edilecek."
                    run={async () => {
                      const r = await ctx.api.post<{ version: number }>(
                        `/api/exhibitions/${encodeURIComponent(ctx.exhibition)}/tickets/${encodeURIComponent(t.ticketId)}/revoke`);
                      tickets.reload();
                      return `Sürüm ${r.version}`;
                    }} />
                )}
                {t.source === "Api" && <span className="muted" title="Kayıt firması API ile yönetilir">API</span>}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {tickets.data && tickets.data.total > pageSize && (
        <div className="pager">
          <button className="btn" disabled={offset === 0} onClick={() => setOffset(Math.max(0, offset - pageSize))}>Önceki</button>
          <span className="muted">{offset + 1}–{Math.min(offset + pageSize, tickets.data.total)} / {tickets.data.total}</span>
          <button className="btn" disabled={offset + pageSize >= tickets.data.total} onClick={() => setOffset(offset + pageSize)}>Sonraki</button>
        </div>
      )}
    </section>
  );
}
