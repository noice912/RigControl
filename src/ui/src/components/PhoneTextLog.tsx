import { call } from "../bridge";
import { useAction, useLive } from "../hooks";
import { Notice, Switch } from "./controls";
import { ModuleProblem } from "./ModuleProblem";
import type { PhoneLogStatus } from "../types";

/** The languages offered for the text log (Whisper's codes). "auto" lets the speech model decide for each piece. */
const LANGUAGES: [string, string][] = [
  ["en", "English"],
  ["auto", "Work it out (less reliable)"],
  ["es", "Spanish"],
  ["fr", "French"],
  ["de", "German"],
  ["pt", "Portuguese"],
  ["it", "Italian"],
  ["nl", "Dutch"],
  ["pl", "Polish"],
  ["sv", "Swedish"],
  ["tr", "Turkish"],
  ["ru", "Russian"],
  ["uk", "Ukrainian"],
  ["ar", "Arabic"],
  ["hi", "Hindi"],
  ["ja", "Japanese"],
  ["ko", "Korean"],
  ["zh", "Chinese"],
];

/**
 * "Text log" on the Phone speaker card: a saved text log of what the phone plays through this PC. Module "phoneLog".
 */
export function PhoneTextLog() {
  const { data: status, setData, error } = useLive("phoneLog.status", "phoneLog.getStatus");
  const { busy, run } = useAction();

  const set = async (patch: { enabled?: boolean; language?: string }) => {
    const r = await run("phoneLog", () => call<PhoneLogStatus>("phoneLog.setSettings", patch));
    if (r) setData(r);
  };
  const openFolder = () => void run("phoneLogFolder", () => call<PhoneLogStatus>("phoneLog.openFolder"));

  const s = status?.settings;
  const known = LANGUAGES.some(([code]) => code === s?.language);

  return (
    <div className="phone-log" aria-label="Phone text log">
      <ModuleProblem name="phoneLog" />
      {error && (
        <Notice tone="error" title="The text log is not available">
          {error}
        </Notice>
      )}
      {s && status && (
        <>
          <Switch
            checked={s.enabled}
            disabled={busy !== null}
            onChange={(v) => void set({ enabled: v })}
            label="Save a text log of what the phone plays"
          />
          <p className="sub">
            Writes down what is said, in one text file per day, in {status.folder}. It only listens while the phone
            itself is playing. Other sound this PC plays at the same moment gets mixed in.
          </p>
          {status.state === "preparing" && <p className="sub">{status.message ?? "Getting speech recognition ready…"}</p>}
          {status.state === "waiting" && <p className="sub">Waiting for the phone to play something.</p>}
          {status.state === "listening" && (
            <p className="sub">
              Listening to the phone{status.outputName ? ` on ${status.outputName}` : ""}.
              {status.device === "gpu" && " Speech recognition runs on the graphics card."}
              {status.device === "cpu" && " Speech recognition runs on the processor."}
            </p>
          )}
          {status.state === "problem" && (
            <Notice tone="warn" title="The text log has a problem">
              {status.message}
            </Notice>
          )}
          {status.lastLines.length > 0 && (
            <div className="phone-log-lines" aria-label="Last lines written" aria-live="polite">
              {status.lastLines.map((line, i) => (
                <p key={`${i}-${line.length}`}>{line}</p>
              ))}
            </div>
          )}
          <div className="field">
            <div className="field-label">
              <span>Language spoken</span>
              <span className="sub">The text is most accurate when this matches what is played.</span>
            </div>
            <div className="field-control">
              <select
                className="select"
                aria-label="Language spoken"
                value={s.language}
                disabled={busy !== null}
                onChange={(e) => void set({ language: e.target.value })}
              >
                {LANGUAGES.map(([code, name]) => (
                  <option key={code} value={code}>
                    {name}
                  </option>
                ))}
                {!known && <option value={s.language}>{s.language}</option>}
              </select>
            </div>
          </div>
          <div className="row">
            <button className="btn" disabled={busy !== null} onClick={openFolder}>
              Open the log folder
            </button>
          </div>
        </>
      )}
    </div>
  );
}
