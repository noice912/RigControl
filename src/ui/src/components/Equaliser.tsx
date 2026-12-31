import { useState } from "react";
import { call } from "../bridge";
import { useLive } from "../hooks";
import { Loading, Notice, Slider, Switch } from "./controls";
import type { EqualiserState } from "../types";

const hz = (f: number) => (f >= 1000 ? `${f / 1000} kHz` : `${f} Hz`);
const db = (v: number) => `${v > 0 ? "+" : ""}${v} dB`;

/** The equaliser of the Mac version, on the Audio page. */
export function Equaliser() {
  const { data, error: loadError } = useLive("equaliser.state", "equaliser.getState");
  const [error, setError] = useState<string | null>(null);

  const set = async (args: { on?: boolean; gains?: number[] }) => {
    setError(null);
    try {
      await call<EqualiserState>("equaliser.set", args);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  };

  const chosen = data?.presets.find((p) => p.gains.every((g, i) => g === data.gains[i]))?.name;

  return (
    <section className="panel" aria-label="Equaliser">
      <div className="panel-head">
        <div>
          <h2>Equaliser</h2>
          <div className="sub">Changes everything this Mac plays on its current output, except RigControl's own sounds.</div>
        </div>
        {data && <Switch label="Equaliser" checked={data.on} disabled={!data.supported} onChange={(on) => void set({ on })} />}
      </div>
      {(error ?? (!data ? loadError : null)) && <Notice tone="error" title="That did not work">{error ?? loadError}</Notice>}
      {!data && !loadError && <Loading what="the equaliser" />}
      {data && !data.supported && <Notice tone="info" title="Not on this macOS">The equaliser needs macOS 14.2 or later.</Notice>}
      {data?.on && data.state === "waiting" && (
        <Notice tone="info" title="Waiting for sound">
          Play something. If this message stays, macOS is not letting RigControl hear it: allow RigControl in System Settings, Privacy &amp; Security, Screen &amp; System Audio
          Recording, then open RigControl again. Until then your sound stays as it was.
        </Notice>
      )}
      {data?.on && data.state === "failed" && (
        <Notice tone="error" title="The equaliser could not start">Your sound stays as it was. Switch it off and on to try again. macOS's number: {data.error}.</Notice>
      )}
      {data?.supported && (
        <>
          <div className="row">
            {data.presets.map((p) => (
              <button key={p.name} className={`btn ${chosen === p.name ? "primary" : ""}`} aria-pressed={chosen === p.name} onClick={() => void set({ gains: p.gains })}>
                {p.name}
              </button>
            ))}
          </div>
          <table className="fan-table">
            <tbody>
              {data.bands.map((f, i) => (
                <tr key={f}>
                  <td>{hz(f)}</td>
                  <td>
                    <Slider label={hz(f)} value={data.gains[i] ?? 0} min={-data.most} max={data.most} format={db} onCommit={(v) => void set({ gains: data.gains.map((g, k) => (k === i ? v : g)) })} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <div className="faint">Raising a band turns the rest down a little, so the sound does not distort.</div>
        </>
      )}
    </section>
  );
}
