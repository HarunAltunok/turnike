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
