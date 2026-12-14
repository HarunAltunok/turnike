// Panelin tek HTTP katmanı. Oturum anahtarı her istekte Authorization başlığıyla gider; 401 gelirse oturum düşer.

export class ApiError extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

export type Session = { token: string; username: string; role: string; tenantId: string | null; expiresAt: string };

export class Api {
  readonly base: string;
  readonly token: string | null;
  private readonly onUnauthorized: () => void;

  constructor(base: string, token: string | null, onUnauthorized: () => void = () => {}) {
    this.base = base.replace(/\/$/, "");
    this.token = token;
    this.onUnauthorized = onUnauthorized;
  }

  url(path: string): string {
    return `${this.base}${path}`;
  }

  private headers(extra?: Record<string, string>): Record<string, string> {
    const h: Record<string, string> = { ...extra };
    if (this.token) h.Authorization = `Bearer ${this.token}`;
    return h;
  }

  async request<T>(method: string, path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
    const init: RequestInit = { method, headers: this.headers(), cache: "no-store", signal };
    if (body instanceof Blob || body instanceof ArrayBuffer) {
      init.body = body;
      (init.headers as Record<string, string>)["Content-Type"] = "application/octet-stream";
    } else if (body !== undefined) {
      init.body = JSON.stringify(body);
      (init.headers as Record<string, string>)["Content-Type"] = "application/json";
    }
    const r = await fetch(this.url(path), init);
    if (r.status === 401 && this.token) this.onUnauthorized();
    if (!r.ok) throw new ApiError(r.status, await errorText(r));
    if (r.status === 204) return undefined as T;
    const text = await r.text();
    return (text ? JSON.parse(text) : undefined) as T;
  }

  get<T>(path: string, signal?: AbortSignal) { return this.request<T>("GET", path, undefined, signal); }
  post<T>(path: string, body?: unknown) { return this.request<T>("POST", path, body ?? {}); }
  put<T>(path: string, body?: unknown) { return this.request<T>("PUT", path, body ?? {}); }
  del<T>(path: string) { return this.request<T>("DELETE", path); }

  /** Dosya indirir (oturum başlığıyla); tarayıcıya sunucunun verdiği adla kaydettirir. */
  async download(path: string, fallbackName: string): Promise<void> {
    const r = await fetch(this.url(path), { headers: this.headers(), cache: "no-store" });
    if (r.status === 401 && this.token) this.onUnauthorized();
    if (!r.ok) throw new ApiError(r.status, await errorText(r));
    const blob = await r.blob();
    const name = fileName(r.headers.get("Content-Disposition")) ?? fallbackName;
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = name;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 10_000);
  }
}

async function errorText(r: Response): Promise<string> {
  try {
    const text = await r.text();
    try {
      const j = JSON.parse(text) as { error?: string; title?: string };
      return j.error ?? j.title ?? `${r.status} ${r.statusText}`;
    } catch {
      return text || `${r.status} ${r.statusText}`;
    }
  } catch {
    return `${r.status} ${r.statusText}`;
  }
}

function fileName(disposition: string | null): string | null {
  if (!disposition) return null;
  const star = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
  if (star) return decodeURIComponent(star[1]);
  const plain = /filename="?([^";]+)"?/i.exec(disposition);
  return plain ? plain[1] : null;
}

export function message(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.status === 403) return "Bu işlem için yetkiniz yok.";
    return e.message;
  }
  if (e instanceof Error) return e.message === "Failed to fetch" ? "Sunucuya ulaşılamadı." : e.message;
  return String(e);
}

const SESSION_PREFIX = "turnike.session.";

/** Oturum sekme kapanınca biter (sessionStorage); ortak bilgisayarda kalıcı oturum bırakılmaz. */
export function loadSession(scope: string): Session | null {
  const raw = sessionStorage.getItem(SESSION_PREFIX + scope);
  if (!raw) return null;
  try {
    const s = JSON.parse(raw) as Session;
    return Date.parse(s.expiresAt) > Date.now() ? s : null;
  } catch {
    return null;
  }
}

export function saveSession(scope: string, s: Session | null) {
  if (s) sessionStorage.setItem(SESSION_PREFIX + scope, JSON.stringify(s));
  else sessionStorage.removeItem(SESSION_PREFIX + scope);
}

export const roleRank: Record<string, number> = { viewer: 1, operator: 2, tenant_admin: 3, platform_admin: 4 };

export function atLeast(role: string | undefined, needed: string): boolean {
  return (roleRank[role ?? ""] ?? 0) >= (roleRank[needed] ?? 99);
}
