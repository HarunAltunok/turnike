import type { Api } from "../api";
import type { Me } from "../types";

/** Değişiklik sayaçları: canlı bildirim geldikçe ilgili ekran veriyi yeniden çeker. */
export type Revisions = { events: number; list: number; tickets: number; reviews: number; authority: number; alarms: number };

export type Ctx = {
  api: Api;
  me: Me;
  /** Firma kapsamlı uçlar için sorgu parçası (platform yöneticisi seçili firmayı açıkça gönderir). */
  tq: string;
  tenant: string | null;
  exhibition: string;
  rev: Revisions;
  canOperate: boolean;
  isAdmin: boolean;
  refresh: () => void;
};

export const enc = encodeURIComponent;
