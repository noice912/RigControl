import { useState, type KeyboardEvent } from "react";
import { call } from "../bridge";
import { useLive } from "../hooks";
import { Loading, Notice, Slider, useConfirm } from "../components/controls";
import { Equaliser } from "../components/Equaliser";
import type { SoundKeys, SoundboardState } from "../types";

const FILTER = "Sounds (*.mp3;*.wav;*.m4a;*.aac;*.aif;*.aiff;*.flac;*.caf)|*.mp3;*.wav;*.m4a;*.aac;*.aif;*.aiff;*.flac;*.caf";

function keyText(k: SoundKeys): string {
  const key = k.code.replace(/^(Key|Digit)/, "").replace(/^Numpad/, "Num ");
  return `${k.control ? "⌃" : ""}${k.option ? "⌥" : ""}${k.shift ? "⇧" : ""}${k.command ? "⌘" : ""}${key}`;
}

/** The Audio page of the Mac version: sounds on buttons, with keys that work in every app. */
export function Soundboard() {
  const { data, error: loadError } = useLive("soundboard.state", "soundboard.getState");
  const [error, setError] = useState<string | null>(null);
  const [waiting, setWaiting] = useState<string | null>(null);
  const { confirm, element: dialog } = useConfirm();

  const run = async (method: string, args?: object) => {
    setError(null);
    try {
      await call<SoundboardState>(`soundboard.${method}`, args);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  };

  const add = async () => {
    const picked = await call<{ path: string | null }>("app.pickFile", { title: "Choose a sound", filter: FILTER }, 600000).catch(() => null);
    if (picked?.path) await run("add", { path: picked.path });
  };

  const takeKeys = (id: string) => (e: KeyboardEvent) => {
    if (waiting !== id) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.code === "Escape") return setWaiting(null);
    if (/^(Meta|Control|Alt|Shift|CapsLock|Fn)/.test(e.code)) return;
    setWaiting(null);
    void run("change", { id, keys: { code: e.code, command: e.metaKey, control: e.ctrlKey, option: e.altKey, shift: e.shiftKey } });
  };

  const remove = async (id: string, name: string) => {
    const yes = await confirm({ title: `Remove "${name}"?`, body: "RigControl deletes its own copy. The file it came from stays.", confirmLabel: "Remove", danger: true });
    if (yes) await run("remove", { id });
  };

  return (
    <div className="page">
      <div className="page-head">
        <h1>Audio</h1>
        <span className="sub">Soundboard and equaliser</span>
      </div>

      {(error ?? (!data ? loadError : null)) && <Notice tone="error" title="That did not work">{error ?? loadError}</Notice>}

      <section className="panel" aria-label="Sounds">
        <div className="panel-head">
          <div>
            <h2>Sounds</h2>
            <div className="sub">They play on this Mac's own output. Other people in a call do not hear them.</div>
          </div>
          <div className="row">
            <button className="btn" disabled={!data?.playing.length} onClick={() => void run("stopAll")}>
              Stop all
            </button>
            <button className="btn primary" onClick={() => void add()}>
              Add a sound
            </button>
          </div>
        </div>
        {!data && !loadError && <Loading what="the sounds" />}
        {data?.sounds.length === 0 && <div className="empty">No sounds yet.</div>}
        {data && data.sounds.length > 0 && (
          <table className="fan-table">
            <thead>
              <tr>
                <th>Sound</th>
                <th>Name</th>
                <th>Volume</th>
                <th>Hotkey</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {data.sounds.map((s) => {
                const playing = data.playing.includes(s.id);
                return (
                  <tr key={s.id}>
                    <td>
                      <button className={`btn ${playing ? "primary" : ""}`} aria-label={`${playing ? "Stop" : "Play"} ${s.name}`} onClick={() => void run(playing ? "stop" : "play", { id: s.id })}>
                        {playing ? "Stop" : "Play"}
                      </button>
                    </td>
                    <td>
                      <input
                        key={s.name}
                        className="input"
                        type="text"
                        aria-label={`Name of ${s.name}`}
                        defaultValue={s.name}
                        maxLength={60}
                        onBlur={(e) => e.target.value.trim() !== s.name && void run("change", { id: s.id, name: e.target.value })}
                      />
                      <div className="faint">{s.seconds.toFixed(1)} s</div>
                    </td>
                    <td>
                      <Slider label={`Volume of ${s.name}`} value={s.volume} min={0} max={100} format={(v) => `${v}%`} onCommit={(v) => void run("change", { id: s.id, volume: v })} />
                    </td>
                    <td>
                      <button className="btn" onClick={() => setWaiting(s.id)} onKeyDown={takeKeys(s.id)} onBlur={() => setWaiting(null)}>
                        {waiting === s.id ? "Press the keys…" : s.keys ? keyText(s.keys) : "Set"}
                      </button>
                      {s.keys && waiting !== s.id && (
                        <button className="btn" aria-label={`Clear the hotkey of ${s.name}`} onClick={() => void run("change", { id: s.id, clearKeys: true })}>
                          Clear
                        </button>
                      )}
                      {s.keysRefused && <div className="faint">Another app has these keys.</div>}
                    </td>
                    <td>
                      <button className="btn" aria-label={`Remove ${s.name}`} onClick={() => void remove(s.id, s.name)}>
                        Remove
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </section>

      <Equaliser />
      {dialog}
    </div>
  );
}
