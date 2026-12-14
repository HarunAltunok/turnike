// Etkinlik kontrol listesi (Master 19.3, 19.4): canlı pilot öncesi, açılıştan önce ve kapanış. Durumu yetkili kişi işaretler;
// otomatik kontroller yalnız kanıt önerir. "Tamam" için kanıt, kabul edilen risk için gerekçe zorunlu.
import { useState } from "react";
import type { CheckItemView, ChecklistView } from "../types";
import { Action, ErrorNote, dateTime, useResource } from "../ui";
import { enc, type Ctx } from "./ctx";

const phases: { id: string; name: string; note: string }[] = [
  { id: "prelive", name: "Canlı pilot öncesi", note: "Gerçek ziyaretçiye kapı açmadan önce bir kez. Her madde imzalı kanıt ister." },
  { id: "opening", name: "Açılıştan önce", note: "Her etkinlik günü, kapılar açılmadan." },
  { id: "closing", name: "Kapanış", note: "Etkinlik bitiminde; çıkışlar açık kalır." },
];

const statusText: Record<string, string> = { open: "Açık", done: "Tamam", accepted_risk: "Kabul edilen risk", na: "Uygulanmaz" };
const statusTone: Record<string, string> = { open: "Review", done: "Allow", accepted_risk: "Review", na: "" };

export function ChecklistTab({ ctx }: { ctx: Ctx }) {
  const base = `/api/exhibitions/${enc(ctx.exhibition)}/checklist`;
  const list = useResource((s) => ctx.api.get<ChecklistView>(base, s), [ctx.api, base, ctx.rev.alarms], 30_000);
  const v = list.data;
  return (
    <>
      <section>
        <h2>Kontrol listesi</h2>
        <p className="note">
          Belge hazırlandı diye madde tamamlanmış sayılmaz. Otomatik kontrol kutunun sağlık sinyalinden kanıt gösterir ama durumu
          değiştirmez. Gerekli maddelerden biri açıkken aşama "hazır değil" görünür.
        </p>
        <ErrorNote error={list.error} />
        <Action label="Tutanağı indir (Markdown)" run={() => ctx.api.download(`${base}.md`, `kontrol-${ctx.exhibition}.md`)} />
      </section>
      {v && phases.map((p) => {
        const s = v.phases[p.id];
        return (
          <section key={p.id}>
            <h2>
              {p.name}{" "}
              <span className={`pill ${s.complete ? "Allow" : "Deny"}`}>{s.complete ? "Hazır" : "Hazır değil"} · {s.ready}/{s.total}</span>
              {s.autoFailing > 0 && <span className="pill Review"> {s.autoFailing} otomatik kontrol kaldı</span>}
            </h2>
            <p className="note">{p.note}</p>
            <table>
              <thead><tr><th>Kontrol</th><th>Kanıt</th><th>Otomatik</th><th>Durum</th><th>İşaretle</th></tr></thead>
              <tbody>
                {v.items.filter((i) => i.phase === p.id).map((i) => <Row key={i.key} i={i} ctx={ctx} base={base} reload={list.reload} />)}
              </tbody>
            </table>
          </section>
        );
      })}
    </>
  );
}

function Row({ i, ctx, base, reload }: { i: CheckItemView; ctx: Ctx; base: string; reload: () => void }) {
  const [status, setStatus] = useState(i.status === "open" ? "done" : i.status);
  const [note, setNote] = useState(i.note ?? "");
  const [owner, setOwner] = useState(i.owner ?? "");
  const save = async (st: string) => {
    await ctx.api.put(`${base}/${enc(i.key)}`, { status: st, note: note.trim() || null, owner: owner.trim() || null });
    reload();
  };
  return (
    <tr>
      <td>
        <strong>{i.title}</strong>{!i.required && <span className="muted"> (isteğe bağlı)</span>}
        <div className="muted">{i.owner ?? i.role}</div>
      </td>
      <td>{i.evidence}{i.note && <div><em>{i.note}</em></div>}</td>
      <td>{i.auto ? <span className={i.auto.passed ? "ok-text" : "bad"}>{i.auto.passed ? "Geçti" : "Kaldı"}: {i.auto.detail}</span> : <span className="muted">—</span>}</td>
      <td>
        <span className={`pill ${statusTone[i.status] ?? ""}`}>{statusText[i.status] ?? i.status}</span>
        {i.updatedBy && <div className="muted">{i.updatedBy} · {dateTime(i.updatedAt)}</div>}
      </td>
      <td>
        {ctx.canOperate ? (
          <div className="ops">
            <select value={status} onChange={(e) => setStatus(e.target.value)}>
              <option value="done">Tamam</option>
              <option value="accepted_risk">Kabul edilen risk</option>
              {!i.required && <option value="na">Uygulanmaz</option>}
            </select>
            <input value={note} onChange={(e) => setNote(e.target.value)} maxLength={2000}
              placeholder={status === "done" ? "Kanıt: ne denendi, nerede kayıtlı" : "Gerekçe"} />
            <input value={owner} onChange={(e) => setOwner(e.target.value)} maxLength={200} placeholder="Sorumlu kişi (isteğe bağlı)" />
            <Action label="Kaydet" kind="primary" run={() => save(status)} />
            {i.status !== "open" && <Action label="Yeniden aç" run={() => save("open")} />}
          </div>
        ) : <span className="muted">Yalnız görüntüleme</span>}
      </td>
    </tr>
  );
}
