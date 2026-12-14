import { call } from "../bridge";
import { useAction, useLive, useQuery } from "../hooks";
import { Notice, Switch } from "./controls";
import { ModuleProblem } from "./ModuleProblem";
import { PhoneTextLog } from "./PhoneTextLog";
import type { PhoneSpeakerPhone, PhoneSpeakerStatus } from "../types";

/** "Phone speaker": this PC plays a paired phone's sound, like a Bluetooth speaker. Module "phoneSpeaker". */
export function PhoneSpeaker() {
  const { data: status, setData, error } = useLive("phoneSpeaker.status", "phoneSpeaker.getStatus");
  const phones = useQuery<PhoneSpeakerPhone[]>("phoneSpeaker.listPhones");
  const { busy, run } = useAction();

  // An empty phoneId means "automatic" to the backend.
  const set = async (patch: { enabled?: boolean; phoneId?: string }) => {
    const r = await run("phoneSpeaker", () => call<PhoneSpeakerStatus>("phoneSpeaker.setSettings", patch));
    if (r) setData(r);
  };

  const s = status?.settings;
  const list = phones.data ?? [];

  return (
    <section className="panel" aria-label="Phone speaker">
      <div className="panel-head">
        <div>
          <h2>Phone speaker</h2>
          <div className="sub">
            Plays your phone's sound through this PC over Bluetooth, like a speaker. The sound is not recorded.
          </div>
        </div>
      </div>
      <ModuleProblem name="phoneSpeaker" />
      {error && (
        <Notice tone="error" title="Phone speaker is not available">
          {error}
        </Notice>
      )}
      {s && (
        <>
          <Switch
            checked={s.enabled}
            disabled={busy !== null}
            onChange={(v) => void set({ enabled: v })}
            label="Play my phone's sound on this PC"
          />
          {s.enabled && status?.state === "waiting" && status.problem && (
            <Notice tone="warn" title="Waiting for the phone">
              {status.problem}
            </Notice>
          )}
          {status?.state === "connecting" && <p className="sub">Connecting to {status.phoneName ?? "the phone"}…</p>}
          {status?.state === "connected" && (
            <p className="sub">
              Connected to {status.phoneName ?? "the phone"}
              {status.outputName ? `, playing on ${status.outputName}` : ""}. If you hear nothing, pick this PC as the
              sound output on the phone.
            </p>
          )}
          <div className="field">
            <div className="field-label">
              <span>Phone</span>
              <span className="sub">Phones paired in Windows' Bluetooth settings. Pair a new one there first.</span>
            </div>
            <div className="field-control">
              <select
                className="select"
                aria-label="Phone"
                value={s.phoneId ?? ""}
                disabled={busy !== null}
                onFocus={() => void phones.reload()}
                onChange={(e) => void set({ phoneId: e.target.value })}
              >
                <option value="">Automatic (the only paired phone)</option>
                {list.map((p) => (
                  <option key={p.id} value={p.id}>
                    {p.name}
                  </option>
                ))}
                {s.phoneId && !list.some((p) => p.id === s.phoneId) && (
                  <option value={s.phoneId}>{status?.phoneName ?? "Not paired"} (not paired right now)</option>
                )}
              </select>
            </div>
          </div>
        </>
      )}
      <PhoneTextLog />
    </section>
  );
}
