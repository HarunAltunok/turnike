// Canlı bildirim: bulut yalnız "şu etkinlikte şu tür değişti" der, ekran veriyi HTTPS ile yeniden çeker.
// Bağlantı yoksa ekran düzenli yoklamaya düşer; bildirim kaçsa bile en geç yoklama aralığında güncellenir.
import { useEffect, useRef, useState } from "react";
import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import type { Api } from "./api";

export type LiveState = "connecting" | "live" | "reconnecting" | "polling";

export type LiveChange = { exhibitionId: string; kinds: string[]; at: string };

/**
 * Etkinliği izler ve her değişiklikte <paramref name="onChange"/> çağırır. Canlı bağlantı kurulamazsa
 * "polling" döner; çağıran taraf yoklama aralığını buna göre seçer.
 */
export function useLive(api: Api, exhibitionId: string | null, onChange: (c: LiveChange) => void): LiveState {
  const [state, setState] = useState<LiveState>("connecting");
  const cb = useRef(onChange);
  cb.current = onChange;

  useEffect(() => {
    if (!exhibitionId || !api.token) {
      setState("polling");
      return;
    }
    let disposed = false;
    const conn = new HubConnectionBuilder()
      .withUrl(api.url("/hubs/live"), { accessTokenFactory: () => api.token ?? "" })
      .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
      .configureLogging(LogLevel.Warning)
      .build();

    conn.on("changed", (c: LiveChange) => {
      if (c.exhibitionId === exhibitionId) cb.current(c);
    });
    conn.onreconnecting(() => !disposed && setState("reconnecting"));
    conn.onreconnected(async () => {
      try {
        await conn.invoke("Watch", exhibitionId);
        if (!disposed) {
          setState("live");
          // Kopukken kaçan değişiklikler: hepsini yeniden çek.
          cb.current({ exhibitionId, kinds: ["*"], at: new Date().toISOString() });
        }
      } catch {
        if (!disposed) setState("polling");
      }
    });
    conn.onclose(() => !disposed && setState("polling"));

    setState("connecting");
    (async () => {
      try {
        await conn.start();
        await conn.invoke("Watch", exhibitionId);
        if (!disposed) setState("live");
      } catch {
        if (!disposed) setState("polling");
      }
    })();

    return () => {
      disposed = true;
      if (conn.state !== HubConnectionState.Disconnected) void conn.stop();
    };
  }, [api, exhibitionId]);

  return state;
}

export const liveLabel: Record<LiveState, string> = {
  connecting: "Canlı bağlantı kuruluyor",
  live: "Canlı",
  reconnecting: "Canlı bağlantı yeniden kuruluyor",
  polling: "Canlı bağlantı yok, düzenli yoklama",
};
