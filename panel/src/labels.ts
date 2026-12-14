// Gerekçe kodlarının görevli için Türkçe karşılıkları (Master 9.4).
export const reasonLabel: Record<string, string> = {
  Allowed: "İzin",
  UnknownCredential: "Bilet bulunamadı",
  AmbiguousCredential: "Birden çok olası kayıt",
  Revoked: "İptal edilmiş",
  OutsideValidity: "Gün/saat uygun değil",
  WrongGateGroup: "Yanlış kapı grubu",
  AlreadyInside: "İçeride görünüyor",
  PendingPassage: "Önceki kapıda açık izin",
  PassageUncertain: "Geçiş belirsiz",
  AlreadyOutside: "Zaten dışarıda",
  ClockUntrusted: "Saat güvenilmez",
  NotReady: "Sistem hazır değil",
  StorageFailure: "Kayıt yapılamadı",
  DeadlineExceeded: "Süre doldu",
  NotAuthoritative: "Bu kutunun yetkisi devredildi",
  TakeoverGapUnresolved: "Devralma boşluğu onaylanmadı",
  GateCommandFailed: "Kapı komutu uygulanmadı",
  SignatureInvalid: "İmzalı QR geçersiz",
};

export const outcomeLabel: Record<string, string> = { Allow: "İzin", Deny: "Ret", Review: "İnceleme" };

export function ago(iso: string | null | undefined, now: number): string {
  if (!iso) return "hiç";
  const s = Math.max(0, Math.round((now - Date.parse(iso)) / 1000));
  if (s < 60) return `${s} sn önce`;
  if (s < 3600) return `${Math.floor(s / 60)} dk önce`;
  return `${Math.floor(s / 3600)} sa önce`;
}

export function time(iso: string): string {
  return new Date(iso).toLocaleTimeString("tr-TR", { timeZone: "Europe/Istanbul" });
}

export const roleLabel: Record<string, string> = {
  platform_admin: "Platform yöneticisi",
  tenant_admin: "Firma yöneticisi",
  operator: "Saha sorumlusu",
  viewer: "İzleyici / hat görevlisi",
};

export const reviewKindLabel: Record<string, string> = {
  authority_duplicate_epoch: "Aynı dönemde iki kutu yetki iddia etti",
  authority_overlap: "Yetkisi düşmüş kutudan giriş kaydı geldi",
};

export const verdictLabel: Record<string, string> = {
  holder: "Yetkili",
  adopt: "Yetkiyi devralmalı",
  superseded: "Yetkisi devredilmiş (girişler kapalı)",
};

export const ticketStatusLabel: Record<string, string> = { Active: "Geçerli", Revoked: "İptal" };

export const sourceLabel: Record<string, string> = { List: "Liste", Kiosk: "Kiosk", Api: "Kayıt firması API" };

export const webhookCategories: { id: string; label: string }[] = [
  { id: "pass", label: "Geçiş ve kararlar" },
  { id: "ticket", label: "Bilet (iptal, kioskta üretilen)" },
  { id: "list", label: "Liste yayını" },
  { id: "review", label: "İnceleme kaydı" },
  { id: "authority", label: "Karar yetkisi değişimi" },
  { id: "alarm", label: "Alarm (açılış ve kapanış)" },
];

export const alarmKindLabel: Record<string, string> = {
  edge_missing: "Kutu yok",
  edge_silent: "Kutu sessiz",
  edge_not_ready: "Kutu girişe hazır değil",
  storage: "Depolama hatası",
  clock: "Saat sorunu",
  sync_backlog: "Eşitleme gecikmesi",
  stale_list: "Eski liste",
  disk_low: "Disk az",
  backup_stale: "Yedek eski",
  latency: "Yanıt süresi yüksek",
  lane_offline: "Kapı kartı kopuk",
  lane_commands: "Kapı komutu sorunu",
  sensor_suspect: "Sensör şüpheli",
};

export const deliveryStatusLabel: Record<string, string> = {
  pending: "Bekliyor", sending: "Gönderiliyor", delivered: "Teslim edildi", failed: "Reddedildi", dead: "Denemeler tükendi", skipped: "Atlandı",
};

export const directionLabel: Record<string, string> = { Entry: "Giriş", Exit: "Çıkış" };
