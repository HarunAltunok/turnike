import { useState, type FormEvent } from "react";
import { Api, message, type Session } from "./api";
import { ErrorNote, Field } from "./ui";

type LoginResponse = { token: string; expiresAt: string; user: { username: string; role: string; tenantId?: string | null } };

export function Login({ base, title, note, onLogin }: { base: string; title: string; note: string; onLogin: (s: Session) => void }) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await new Api(base, null).post<LoginResponse>("/api/auth/login", { username, password });
      setPassword("");
      onLogin({ token: r.token, expiresAt: r.expiresAt, username: r.user.username, role: r.user.role, tenantId: r.user.tenantId ?? null });
    } catch (err) {
      setError(message(err));
    } finally {
      setBusy(false);
    }
  };

  return (
    <form className="login" onSubmit={submit}>
      <h2>{title}</h2>
      <p className="muted">{note}</p>
      <Field label="Kullanıcı adı">
        <input autoComplete="username" value={username} onChange={(e) => setUsername(e.target.value)} required autoFocus />
      </Field>
      <Field label="Parola">
        <input type="password" autoComplete="current-password" value={password} onChange={(e) => setPassword(e.target.value)} required />
      </Field>
      <ErrorNote error={error} />
      <button className="btn primary" disabled={busy}>{busy ? "Giriş yapılıyor…" : "Giriş yap"}</button>
    </form>
  );
}
