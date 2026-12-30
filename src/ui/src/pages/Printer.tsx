import { useEffect, useRef, useState } from "react";
import { call } from "../bridge";
import { useApp } from "../appContext";
import { useAction, useLive, useQuery } from "../hooks";
import type {
  PrinterAms,
  PrinterCalibration,
  PrinterCamera,
  PrinterFan,
  PrinterJob,
  PrinterQueueResult,
  PrinterQueueStep,
  PrinterSlice,
  PrinterSlicer,
  PrinterStatus,
  PrinterTemp,
} from "../types";
import { fmtTemp, toUnit, unitLabel, useTempUnit, type TempUnit } from "../units";
import { Loading, Meter, Notice, Segmented, Slider, Switch, useConfirm } from "../components/controls";

/** The printer's own words for what it is doing, in plain English. Anything else is shown as it came. */
const STATE_WORDS: Record<string, string> = {
  IDLE: "Idle",
  PREPARE: "Getting ready",
  SLICING: "Getting ready",
  RUNNING: "Printing",
  PAUSE: "Paused",
  FINISH: "Finished",
  FAILED: "Failed",
};

/** A step waiting in the queue, with the words it is listed under. */
type Queued = PrinterQueueStep & { label: string };

/** Sends a control now, or puts it in the queue when steps are being collected. */
type Send = (key: string, label: string, method: string, args?: unknown, success?: string) => Promise<void>;

/** Roughly how hot each part can get, so the bars mean something when nothing is being heated. */
function fullScale(t: PrinterTemp): number {
  if (t.targetC) return t.targetC;
  const name = t.name.toLowerCase();
  return name.includes("nozzle") ? 300 : name === "bed" ? 110 : 65;
}

function timeLeft(minutes: number): string {
  if (minutes < 1) return "Less than a minute";
  const h = Math.floor(minutes / 60);
  const m = minutes % 60;
  return h > 0 ? `${h} h ${m} min` : `${m} min`;
}

/** What was typed, in the unit the app shows, as whole °C. Null when it is not a number. */
function typedToC(text: string, unit: TempUnit): number | null {
  const v = Number(text.replace(",", "."));
  if (text.trim() === "" || !Number.isFinite(v)) return null;
  return Math.round(unit === "F" ? ((v - 32) * 5) / 9 : v);
}

const shownTemp = (celsius: number, unit: TempUnit) => `${Math.round(toUnit(celsius, unit))}${unitLabel(unit)}`;

function TempMeter({ t, unit }: { t: PrinterTemp; unit: TempUnit }) {
  return (
    <Meter
      label={t.name}
      value={fmtTemp(t.nowC, unit)}
      unit={unitLabel(unit)}
      fraction={Math.max(0, Math.min(1, t.nowC / fullScale(t)))}
      detail={t.targetC ? `heating to ${fmtTemp(t.targetC, unit)}${unitLabel(unit)}` : undefined}
    />
  );
}

/** The form shown while no printer is paired. The access code is only ever kept in this box until it is sent. */
function PairForm({ onPaired }: { onPaired: (s: PrinterStatus) => void }) {
  const { notWindows } = useApp();
  const { busy, run } = useAction();
  const [address, setAddress] = useState("");
  const [code, setCode] = useState("");
  const ready = address.trim().length > 0 && code.trim().length > 0;

  const pair = async () => {
    const s = await run("pair", () => call<PrinterStatus>("printer.pair", { address: address.trim(), accessCode: code.trim() }, 30000));
    if (s) {
      setCode("");
      onPaired(s);
    }
  };

  return (
    <section className="panel">
      <div className="panel-head">
        <div>
          <h2>Connect a Bambu Lab printer</h2>
          <div className="sub">
            RigControl talks to the printer directly on your own network. Nothing goes through Bambu's cloud, and RigControl does not search your network
            for printers: you type where it is.
          </div>
        </div>
      </div>
      <form
        onSubmit={(e) => {
          e.preventDefault();
          if (ready && busy === null) void pair();
        }}
      >
        <div className="field">
          <div className="field-label">
            <span>Printer's address</span>
            <span className="sub">Shown on the printer's screen in its network settings, as "IP". It looks like 192.168.1.100.</span>
          </div>
          <div className="field-control">
            <input
              className="input"
              style={{ width: 190 }}
              value={address}
              inputMode="decimal"
              placeholder="192.168.1.100"
              aria-label="Printer's address"
              autoComplete="off"
              spellCheck={false}
              disabled={busy !== null}
              onChange={(e) => setAddress(e.target.value)}
            />
          </div>
        </div>
        <div className="field">
          <div className="field-label">
            <span>Access code</span>
            <span className="sub">On the printer's screen: Settings &gt; LAN Only. You do not need to switch LAN Only on.</span>
          </div>
          <div className="field-control">
            <input
              className="input"
              style={{ width: 190 }}
              type="password"
              value={code}
              placeholder="8 letters and numbers"
              aria-label="Access code"
              autoComplete="off"
              spellCheck={false}
              disabled={busy !== null}
              onChange={(e) => setCode(e.target.value)}
            />
          </div>
        </div>
        <div className="spread" style={{ marginTop: 14 }}>
          <span className="sub">The access code is kept protected for your {notWindows ? "user" : "Windows"} account and is only ever sent to this printer.</span>
          <button className="btn primary" type="submit" disabled={!ready || busy !== null}>
            {busy === "pair" ? "Connecting…" : "Connect"}
          </button>
        </div>
      </form>
    </section>
  );
}

/** One filament unit: what is in it and, for a unit with a heater, its drying. */
function AmsRow(props: { a: PrinterAms; unit: TempUnit; busy: string | null; printing: boolean; send: Send }) {
  const { a, unit, busy, printing, send } = props;
  const [temp, setTemp] = useState(() => (a.dryMinC !== null ? String(Math.round(toUnit(a.dryMinC, unit))) : ""));
  const [hours, setHours] = useState("8");
  const tempC = typedToC(temp, unit);
  const h = Number(hours);
  const tempOk = tempC !== null && a.dryMinC !== null && a.dryMaxC !== null && tempC >= a.dryMinC && tempC <= a.dryMaxC;
  const hoursOk = Number.isInteger(h) && h >= 1 && h <= 24;
  const loaded = a.slots.some((s) => s.material);

  return (
    <div className="field">
      <div className="field-label">
        <span>
          AMS {a.unit}
          {a.name !== "AMS" && <span className="faint"> · {a.name}</span>}
        </span>
        <span className="sub">
          {[
            a.humidityPercent !== null ? `${a.humidityPercent}% humidity` : null,
            a.tempC !== null ? `${fmtTemp(a.tempC, unit)}${unitLabel(unit)} inside` : null,
            a.dryMinutesLeft !== null ? `drying${a.dryTargetC !== null ? ` at ${shownTemp(a.dryTargetC, unit)}` : ""}, ${timeLeft(a.dryMinutesLeft)} left` : null,
          ]
            .filter(Boolean)
            .join(" · ")}
        </span>
      </div>
      <div className="field-control">
        <div className="stack" style={{ alignItems: "flex-end" }}>
          <div className="row" style={{ justifyContent: "flex-end" }}>
            {a.slots.map((s) => (
              <span className="badge" key={s.slot} style={{ marginLeft: 0, opacity: s.material ? 1 : 0.55 }}>
                {s.color && (
                  <span
                    aria-hidden="true"
                    style={{ display: "inline-block", width: 9, height: 9, borderRadius: 9, marginRight: 6, background: s.color, border: "1px solid rgba(255,255,255,0.35)" }}
                  />
                )}
                {s.material ? `${s.slot}: ${s.material}${s.remainPercent !== null ? `, ${s.remainPercent}% left` : ""}` : `${s.slot}: empty`}
              </span>
            ))}
          </div>
          {a.canDry && a.dryMinutesLeft !== null && (
            <button className="btn small" disabled={busy !== null} onClick={() => void send(`dry-${a.unit}`, `Stop drying AMS ${a.unit}`, "printer.stopDrying", { unit: a.unit }, `AMS ${a.unit} stopped drying.`)}>
              Stop drying
            </button>
          )}
          {a.canDry && a.dryMinutesLeft === null && a.dryMinC !== null && a.dryMaxC !== null && (
            <div className="row" style={{ justifyContent: "flex-end" }}>
              <span className="sub">Dry at</span>
              <input
                className="input num"
                style={{ width: 64 }}
                value={temp}
                inputMode="numeric"
                aria-label={`AMS ${a.unit} drying temperature in ${unitLabel(unit)}`}
                title={`${shownTemp(a.dryMinC, unit)} to ${shownTemp(a.dryMaxC, unit)}`}
                disabled={busy !== null}
                onChange={(e) => setTemp(e.target.value)}
              />
              <span className="sub">{unitLabel(unit)} for</span>
              <input
                className="input num"
                style={{ width: 52 }}
                value={hours}
                inputMode="numeric"
                aria-label={`AMS ${a.unit} drying time in hours`}
                title="1 to 24 hours"
                disabled={busy !== null}
                onChange={(e) => setHours(e.target.value)}
              />
              <span className="sub">h</span>
              <button
                className="btn small"
                disabled={busy !== null || !tempOk || !hoursOk || !loaded || printing}
                title={
                  printing
                    ? "Not while a print is running"
                    : !loaded
                      ? "There is no filament in this unit"
                      : !tempOk
                        ? `This unit dries between ${shownTemp(a.dryMinC, unit)} and ${shownTemp(a.dryMaxC, unit)}`
                        : !hoursOk
                          ? "1 to 24 whole hours"
                          : undefined
                }
                onClick={() =>
                  void send(
                    `dry-${a.unit}`,
                    `Dry AMS ${a.unit} at ${shownTemp(tempC!, unit)} for ${h} h`,
                    "printer.startDrying",
                    { unit: a.unit, tempC, hours: h },
                    `AMS ${a.unit} started drying.`,
                  )
                }
              >
                Dry
              </button>
            </div>
          )}
        </div>
      </div>
    </div>
  );
}

/** A loaded slot as a choice for a filament: "2-1" is unit 2, slot 1. */
type SlotOption = { key: string; unit: number; slot: number; label: string };

/** The loaded slots a filament can come from: the same kind, and on the nozzle the file was sliced for when that is known. */
function slotsFor(status: PrinterStatus, type: string, nozzle: string | null): SlotOption[] {
  const options: SlotOption[] = [];
  for (const a of status.ams) {
    if (a.unit > 4) continue;
    if (nozzle && a.feeds && a.feeds !== nozzle) continue;
    for (const s of a.slots) {
      if (s.type && s.type.toLowerCase() === type.toLowerCase() && s.slot <= 4)
        options.push({
          key: `${a.unit}-${s.slot}`,
          unit: a.unit,
          slot: s.slot,
          label: `AMS ${a.unit} slot ${s.slot}: ${s.material ?? s.type}${s.remainPercent !== null ? ` (${s.remainPercent}% left)` : ""}`,
        });
    }
  }
  return options;
}

/** A file that is on the printer: pick the plate and which slot feeds each filament, then start it. */
function JobRow(props: {
  job: PrinterJob;
  status: PrinterStatus;
  busy: string | null;
  printing: boolean;
  /** The spool the file was sliced for here ("2-1" is unit 2, slot 1), when it was. */
  slicedFor?: string;
  run: (key: string, method: string, params: unknown, success?: string) => Promise<void>;
  confirm: ReturnType<typeof useConfirm>["confirm"];
}) {
  const { job, status, busy, printing, slicedFor, run, confirm } = props;
  const [plateNo, setPlateNo] = useState(job.plates[0]?.plate ?? 1);
  const [chosen, setChosen] = useState<Record<number, string>>(() => {
    const only = job.plates[0]?.filaments.length === 1 ? job.plates[0].filaments[0] : undefined;
    return slicedFor && only ? { [only.id]: slicedFor } : {};
  });
  const [bedLevelling, setBedLevelling] = useState(true);
  const plate = job.plates.find((p) => p.plate === plateNo) ?? job.plates[0];
  if (!plate) return null;

  const rows = plate.filaments.map((f) => {
    const options = slotsFor(status, f.type, f.nozzle);
    // The only fitting slot is taken without asking; with several, the user says which.
    const key = chosen[f.id] ?? (options.length === 1 ? options[0]!.key : "");
    return { f, options, picked: options.find((o) => o.key === key) ?? null };
  });
  const known = plate.filaments.length > 0;
  const ready = known && rows.every((r) => r.picked);

  const start = async () => {
    const ok = await confirm({
      title: "Start this print?",
      body: (
        <>
          {job.name}, plate {plate.plate}
          {plate.minutes !== null ? `, about ${timeLeft(plate.minutes)}` : ""}.
          <ul style={{ margin: "8px 0", paddingLeft: 20 }}>
            {rows.map((r) => (
              <li key={r.f.id}>
                Filament {r.f.id} ({r.f.type}) from {r.picked!.label}
              </li>
            ))}
          </ul>
          The build plate must be empty and clean. The printer starts heating and moving straight away.
        </>
      ),
      confirmLabel: "Start printing",
    });
    if (!ok) return;
    await run(
      `start-${job.name}`,
      "printer.startJob",
      { name: job.name, plate: plate.plate, bedLevelling, mapping: rows.map((r) => ({ filament: r.f.id, unit: r.picked!.unit, slot: r.picked!.slot })) },
      "The printer is starting the print.",
    );
  };

  return (
    <div className="field">
      <div className="field-label">
        <span>{job.name}</span>
        <span className="sub">
          On the printer · {job.sizeMB} MB
          {plate.minutes !== null ? ` · about ${timeLeft(plate.minutes)}` : ""}
        </span>
        {!known && (
          <span className="sub">This file does not say which filaments it uses, so start it from the printer's screen, where you can choose them.</span>
        )}
      </div>
      <div className="field-control">
        <div className="stack" style={{ alignItems: "flex-end" }}>
          {job.plates.length > 1 && (
            <div className="row" style={{ justifyContent: "flex-end" }}>
              <span className="sub">Plate</span>
              <select className="select" value={plate.plate} aria-label={`Plate of ${job.name}`} disabled={busy !== null} onChange={(e) => setPlateNo(Number(e.target.value))}>
                {job.plates.map((p) => (
                  <option key={p.plate} value={p.plate}>
                    {p.plate}
                  </option>
                ))}
              </select>
            </div>
          )}
          {rows.map((r) => (
            <div className="row" key={r.f.id} style={{ justifyContent: "flex-end" }}>
              <span className="sub">
                {r.f.color && (
                  <span
                    aria-hidden="true"
                    style={{ display: "inline-block", width: 9, height: 9, borderRadius: 9, marginRight: 6, background: r.f.color, border: "1px solid rgba(255,255,255,0.35)" }}
                  />
                )}
                Filament {r.f.id}: {r.f.type}
                {r.f.grams !== null ? `, ${r.f.grams} g` : ""}
              </span>
              {r.options.length === 0 ? (
                <span className="badge warn">No {r.f.type} is loaded</span>
              ) : (
                <select
                  className="select"
                  value={r.picked?.key ?? ""}
                  aria-label={`Slot for filament ${r.f.id}`}
                  disabled={busy !== null}
                  onChange={(e) => setChosen((c) => ({ ...c, [r.f.id]: e.target.value }))}
                >
                  {r.options.length > 1 && <option value="">Choose a slot…</option>}
                  {r.options.map((o) => (
                    <option key={o.key} value={o.key}>
                      {o.label}
                    </option>
                  ))}
                </select>
              )}
            </div>
          ))}
          <div className="row" style={{ justifyContent: "flex-end" }}>
            {known && <Switch checked={bedLevelling} disabled={busy !== null} label="Level the bed first" onChange={setBedLevelling} />}
            <button
              className="btn small"
              disabled={busy !== null || printing}
              title={printing ? "Not while a print is running" : undefined}
              onClick={() => void run(`remove-${job.name}`, "printer.removeJob", { name: job.name }, "The file was removed from the printer.")}
            >
              Remove from printer
            </button>
            {known && (
              <button
                className="btn small primary"
                disabled={busy !== null || printing || !ready}
                title={printing ? "The printer is busy with a print" : !ready ? "Every filament needs a loaded slot of the same kind" : undefined}
                onClick={() => void start()}
              >
                {busy === `start-${job.name}` ? "Starting…" : "Start print"}
              </button>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}

/** Choosing a model or a sliced file on this PC, slicing a model for a loaded spool, and putting the result on the printer. */
function SendJob(props: { status: PrinterStatus; busy: string | null; run: ReturnType<typeof useAction>["run"]; onSent: () => void; onSliced: (name: string, slotKey: string) => void }) {
  const { status, busy, run, onSent, onSliced } = props;
  const [picked, setPicked] = useState<{ path: string; job: PrinterJob; note?: string } | null>(null);
  /** A model that still has to be sliced, and the slot chosen for it ("2-1" is unit 2, slot 1). */
  const [model, setModel] = useState<string | null>(null);
  const [slotKey, setSlotKey] = useState("");
  const upload = useLive("printer.upload").data;
  const slicer = useQuery<PrinterSlicer>("printer.getSlicer").data;
  // The plate that is on the printer: asked once, then the one chosen last time is offered again.
  const [plateChoice, setPlateChoice] = useState<string | null>(null);
  const plate = plateChoice ?? slicer?.buildPlate ?? "";

  const spools = status.ams
    .filter((a) => a.unit <= 4)
    .flatMap((a) =>
      a.slots
        .filter((s) => s.type && s.slot <= 4)
        .map((s) => ({
          key: `${a.unit}-${s.slot}`,
          unit: a.unit,
          slot: s.slot,
          label: `AMS ${a.unit} slot ${s.slot}: ${s.material ?? s.type}${s.remainPercent !== null ? ` (${s.remainPercent}% left)` : ""}${a.feeds ? `, ${a.feeds} nozzle` : ""}${a.dryMinutesLeft !== null ? ", drying" : ""}`,
        })),
    );
  const spool = spools.find((s) => s.key === slotKey) ?? null;

  const choose = async () => {
    const file = await run("pick", () =>
      call<{ path: string | null }>("app.pickFile", { title: "Choose a model or a sliced print file", filter: "Models and sliced files (*.stl;*.obj;*.step;*.stp;*.3mf)|*.stl;*.obj;*.step;*.stp;*.3mf" }, 600000),
    );
    if (!file?.path) return;
    setPicked(null);
    setModel(null);
    if (!file.path.toLowerCase().endsWith(".3mf")) {
      // A model: it is sliced here first, once a spool has been chosen for it.
      setModel(file.path);
      return;
    }
    const job = await run("inspect", () => call<PrinterJob>("printer.inspectJob", { path: file.path }));
    if (job) setPicked({ path: file.path, job });
  };

  const slice = async () => {
    if (!model || !spool || !plate) return;
    const sliced = await run("slice", () => call<PrinterSlice>("printer.sliceModel", { path: model, unit: spool.unit, slot: spool.slot, buildPlate: plate }, 660000));
    if (!sliced) return;
    onSliced(sliced.job.name, `${sliced.unit}-${sliced.slot}`);
    setModel(null);
    setPicked({ path: sliced.path, job: sliced.job, note: `Sliced with ${sliced.filament}, ${sliced.process}, for the ${sliced.buildPlate}.` });
  };

  const send = async () => {
    if (!picked) return;
    // A large file over Wi-Fi takes minutes.
    const sent = await run("send", () => call<PrinterJob>("printer.sendJob", { path: picked.path }, 1800000), "The file is on the printer.");
    if (sent) {
      setPicked(null);
      onSent();
    }
  };

  return (
    <div className="field">
      <div className="field-label">
        <span>Send a file to the printer</span>
        <span className="sub">
          {picked
            ? `${picked.job.name} · ${picked.job.sizeMB} MB · ${picked.job.plates.length === 1 ? "1 plate" : `${picked.job.plates.length} plates`}${picked.job.plates[0]?.minutes ? ` · about ${timeLeft(picked.job.plates[0].minutes)}` : ""}`
            : model
              ? slicer && !slicer.available
                ? (slicer.problem ?? "No slicer is installed on this PC.")
                : `${model.split(/[\\/]/).pop()} is a model. Choose the spool to print it with and the build plate that is on the printer, and RigControl slices it with Bambu Studio's own settings for this printer.`
              : "A model (.stl, .obj, .step), which RigControl slices for you, or an already sliced project (.3mf). Sending starts nothing."}
        </span>
        {picked?.note && <span className="sub">{picked.note}</span>}
        {busy === "slice" && <span className="sub">Slicing… this usually takes a few seconds.</span>}
        {busy === "send" && upload && !upload.done && <span className="sub">Sending… {upload.percent}%</span>}
      </div>
      <div className="field-control">
        <div className="row" style={{ justifyContent: "flex-end" }}>
          {model && slicer?.available !== false && (
            <>
              <select
                className="select"
                value={plate}
                aria-label="Build plate on the printer"
                title="The printer checks the plate and pauses a print that was sliced for another one"
                disabled={busy !== null}
                onChange={(e) => setPlateChoice(e.target.value)}
              >
                <option value="">Choose the build plate…</option>
                {(slicer?.buildPlates ?? []).map((p) => (
                  <option key={p} value={p}>
                    {p}
                  </option>
                ))}
              </select>
              <select className="select" value={slotKey} aria-label="Spool to print the model with" disabled={busy !== null} onChange={(e) => setSlotKey(e.target.value)}>
                <option value="">{spools.length === 0 ? "No filament is loaded" : "Choose a spool…"}</option>
                {spools.map((s) => (
                  <option key={s.key} value={s.key}>
                    {s.label}
                  </option>
                ))}
              </select>
              <button className="btn small primary" disabled={busy !== null || !spool || !plate} onClick={() => void slice()}>
                {busy === "slice" ? "Slicing…" : "Slice"}
              </button>
            </>
          )}
          <button className="btn small" disabled={busy !== null} onClick={() => void choose()}>
            {picked || model ? "Choose another…" : "Choose a file…"}
          </button>
          {picked && (
            <button className="btn small primary" disabled={busy !== null} onClick={() => void send()}>
              {busy === "send" ? "Sending…" : "Send to printer"}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/** The chamber's heating: a target, or off. */
function ChamberRow(props: { status: PrinterStatus; unit: TempUnit; busy: string | null; send: Send }) {
  const { status, unit, busy, send } = props;
  const min = status.chamberMinC!;
  const max = status.chamberMaxC!;
  const now = status.temps.find((t) => t.name === "Chamber");
  const [temp, setTemp] = useState(() => String(Math.round(toUnit(now?.targetC ?? 40, unit))));
  const tempC = typedToC(temp, unit);
  const ok = tempC !== null && tempC >= min && tempC <= max;

  return (
    <div className="field">
      <div className="field-label">
        <span>Chamber heating</span>
        <span className="sub">
          {now?.targetC ? `Heating to ${shownTemp(now.targetC, unit)}.` : "Off."} Can be set from {shownTemp(min, unit)} to {shownTemp(max, unit)}.
        </span>
      </div>
      <div className="field-control">
        <div className="row" style={{ justifyContent: "flex-end" }}>
          <input
            className="input num"
            style={{ width: 64 }}
            value={temp}
            inputMode="numeric"
            aria-label={`Chamber temperature in ${unitLabel(unit)}`}
            disabled={busy !== null}
            onChange={(e) => setTemp(e.target.value)}
          />
          <span className="sub">{unitLabel(unit)}</span>
          <button
            className="btn small"
            disabled={busy !== null || !ok}
            title={ok ? undefined : `${shownTemp(min, unit)} to ${shownTemp(max, unit)}`}
            onClick={() => void send("chamber", `Heat the chamber to ${shownTemp(tempC!, unit)}`, "printer.setChamberTarget", { tempC }, "The chamber target is set.")}
          >
            Set
          </button>
          <button
            className="btn small"
            disabled={busy !== null}
            onClick={() => void send("chamber", "Switch chamber heating off", "printer.setChamberTarget", { tempC: 0 }, "Chamber heating is off.")}
          >
            Off
          </button>
        </div>
      </div>
    </div>
  );
}

const CAMERA_KEY = "rigcontrol.printer.camera";

function rememberedCamera(): boolean {
  try {
    return window.localStorage.getItem(CAMERA_KEY) === "1";
  } catch {
    return false;
  }
}

/**
 * The printer's live camera view. Nothing is read from the camera until it is switched on here, and asking for
 * pictures is what keeps it running: when this page is closed or hidden, the camera stops by itself.
 */
function CameraPanel() {
  const [on, setOn] = useState(rememberedCamera);
  const [frame, setFrame] = useState<PrinterCamera | null>(null);
  /** The picture alone, over the whole window (and the whole screen where the window allows it). */
  const [full, setFull] = useState(false);

  const fullRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!full) return;
    // Asked once, right after the click that opened it: the whole screen where the window allows it. Where it does
    // not, the view still fills the whole window.
    void fullRef.current?.requestFullscreen?.().catch(() => {});
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setFull(false);
    };
    // Leaving the screen's own full-screen mode (Esc, or the system's way) closes the large view too.
    const onChange = () => {
      if (!document.fullscreenElement) setFull(false);
    };
    window.addEventListener("keydown", onKey);
    document.addEventListener("fullscreenchange", onChange);
    return () => {
      window.removeEventListener("keydown", onKey);
      document.removeEventListener("fullscreenchange", onChange);
      if (document.fullscreenElement) void document.exitFullscreen().catch(() => {});
    };
  }, [full]);

  useEffect(() => {
    if (!on) {
      setFrame(null);
      return;
    }
    let stopped = false;
    let timer: number | undefined;
    const tick = async () => {
      // A window nobody can see asks for nothing, so the camera is let go.
      if (!document.hidden) {
        try {
          const next = await call<PrinterCamera>("printer.getCameraFrame", undefined, 8000);
          // Between two pictures the last one stays up instead of flickering away.
          if (!stopped) setFrame((last) => (next.jpeg || next.problem || !next.available || !last?.jpeg ? next : { ...next, jpeg: last.jpeg }));
        } catch (e) {
          if (!stopped) setFrame({ available: false, jpeg: null, at: null, problem: e instanceof Error ? e.message : "The camera view is not answering." });
        }
      }
      // The camera gives eight pictures a second; asking a little more often than that shows every one of them.
      if (!stopped) timer = window.setTimeout(() => void tick(), document.hidden ? 1500 : 100);
    };
    void tick();
    return () => {
      stopped = true;
      window.clearTimeout(timer);
    };
  }, [on]);

  const toggle = (value: boolean) => {
    setOn(value);
    try {
      window.localStorage.setItem(CAMERA_KEY, value ? "1" : "0");
    } catch {
      // Not remembered, that is all.
    }
  };

  return (
    <section className="panel" aria-label="Camera">
      <div className="panel-head">
        <div>
          <h2>Camera</h2>
          <div className="sub">The printer's own camera, straight from the printer. It only runs while it is shown here or on a linked phone.</div>
        </div>
        <div className="row">
          {on && frame?.jpeg && (
            <button className="btn small" onClick={() => setFull(true)}>
              Full screen
            </button>
          )}
          <Switch checked={on} label={on ? "On" : "Off"} onChange={toggle} />
        </div>
      </div>
      {on && frame?.jpeg && (
        <img
          src={`data:image/jpeg;base64,${frame.jpeg}`}
          alt="Live view from the printer's camera"
          title="Click for full screen"
          style={{ display: "block", width: "100%", borderRadius: 8, margin: "0 auto", cursor: "zoom-in" }}
          onClick={() => setFull(true)}
        />
      )}
      {on && full && frame?.jpeg && (
        <div
          role="dialog"
          aria-label="The printer's camera, full screen"
          ref={fullRef}
          onClick={() => setFull(false)}
          style={{ position: "fixed", inset: 0, zIndex: 1000, background: "#000", display: "flex", alignItems: "center", justifyContent: "center", cursor: "zoom-out" }}
        >
          <img
            src={`data:image/jpeg;base64,${frame.jpeg}`}
            alt="Live view from the printer's camera"
            style={{ maxWidth: "100%", maxHeight: "100%", width: "100%", height: "100%", objectFit: "contain" }}
          />
          <span style={{ position: "absolute", right: 16, bottom: 12, color: "rgba(255,255,255,0.6)", fontSize: 13 }}>Click or press Esc to close</span>
        </div>
      )}
      {on && frame && !frame.jpeg && !frame.problem && frame.available && <div className="sub">Starting the camera…</div>}
      {on && !frame && <div className="sub">Starting the camera…</div>}
      {on && frame?.problem && (
        <Notice tone="warn" title="The camera view is not running">
          {frame.problem}
        </Notice>
      )}
    </section>
  );
}

/** A nozzle or the bed: a target that can be set while nothing is printing. */
function HeatRow(props: {
  label: string;
  now: PrinterTemp | undefined;
  maxC: number;
  /** What the box starts with when the part is not being heated. */
  startC: number;
  unit: TempUnit;
  busy: string | null;
  printing: boolean;
  onSet: (tempC: number) => void;
  onOff: () => void;
}) {
  const { label, now, maxC, unit, busy, printing } = props;
  const [temp, setTemp] = useState(() => String(Math.round(toUnit(now?.targetC ?? props.startC, unit))));
  const tempC = typedToC(temp, unit);
  const ok = tempC !== null && tempC >= 1 && tempC <= maxC;

  return (
    <div className="field">
      <div className="field-label">
        <span>{label}</span>
        <span className="sub">
          {now?.targetC ? `Heating to ${shownTemp(now.targetC, unit)}.` : "Off."}{" "}
          {printing ? "The print sets this itself while it runs." : `Can be set up to ${shownTemp(maxC, unit)}.`}
        </span>
      </div>
      <div className="field-control">
        <div className="row" style={{ justifyContent: "flex-end" }}>
          <input
            className="input num"
            style={{ width: 64 }}
            value={temp}
            inputMode="numeric"
            aria-label={`${label} temperature in ${unitLabel(unit)}`}
            disabled={busy !== null || printing}
            onChange={(e) => setTemp(e.target.value)}
          />
          <span className="sub">{unitLabel(unit)}</span>
          <button
            className="btn small"
            disabled={busy !== null || printing || !ok}
            title={printing ? "Not while a print is running" : ok ? undefined : `Up to ${shownTemp(maxC, unit)}`}
            onClick={() => props.onSet(tempC!)}
          >
            Set
          </button>
          <button className="btn small" disabled={busy !== null || printing} title={printing ? "Not while a print is running" : undefined} onClick={props.onOff}>
            Off
          </button>
        </div>
      </div>
    </div>
  );
}

/** One fan: how fast it runs, and a slider when the air mode the printer is in leaves it to the user. */
function FanRow(props: { fan: PrinterFan; busy: string | null; onSet: (percent: number) => void }) {
  const { fan, busy } = props;
  return (
    <div className="field">
      <div className="field-label">
        <span>{fan.name}</span>
        <span className="sub">
          {fan.mode === "off"
            ? "Stays off in this air mode."
            : fan.mode === "auto"
              ? `The printer runs it by itself in this air mode${fan.percent ? ` (${fan.percent}% now)` : ""}.`
              : fan.percent === null
                ? "Speed not reported."
                : fan.percent === 0
                  ? "Off."
                  : `Running at ${fan.percent}%.`}
        </span>
      </div>
      <div className="field-control">
        {fan.mode === "set" && (
          <Slider
            label={`${fan.name} speed`}
            value={fan.percent ?? 0}
            min={0}
            max={100}
            step={10}
            disabled={busy !== null}
            format={(v) => (v === 0 ? "Off" : `${v}%`)}
            onCommit={(v) => {
              if (v !== (fan.percent ?? 0)) props.onSet(v);
            }}
          />
        )}
      </div>
    </div>
  );
}

const CALIBRATION_WORDS: Record<PrinterCalibration, { label: string; about: string }> = {
  bedLevelling: { label: "Bed levelling", about: "Measures the build plate so the first layer goes down evenly." },
  vibration: { label: "Vibration compensation", about: "Measures how the printer shakes at speed. It is loud for a moment." },
  motorNoise: { label: "Motor noise cancellation", about: "Tunes the motors so they run more quietly." },
  nozzleOffset: { label: "Nozzle offset calibration", about: "Measures where the two nozzles sit relative to each other." },
  highTempBed: {
    label: "High-temperature bed levelling",
    about: "Levels the bed while it is hot, for materials printed on a hot bed. Unload the filament from the nozzles first, or it can soften inside them.",
  },
};

/** What "Full calibration" runs: everything except the hot-bed levelling, which needs the filament unloaded first. */
const FULL_CALIBRATION: PrinterCalibration[] = ["bedLevelling", "vibration", "motorNoise", "nozzleOffset"];

function CalibrationPanel(props: { status: PrinterStatus; busy: string | null; printing: boolean; start: (steps: PrinterCalibration[]) => void }) {
  const { status, busy, printing } = props;
  const [chosen, setChosen] = useState<PrinterCalibration[]>([]);
  const full = status.calibrations.filter((s) => FULL_CALIBRATION.includes(s));
  const picked = status.calibrations.filter((s) => chosen.includes(s));

  return (
    <section className="panel" aria-label="Calibration">
      <div className="panel-head">
        <div>
          <h2>Calibration</h2>
          <div className="sub">
            The printer runs these by itself and shows them as a job. It moves, heats up and can take a good while, so start them with an empty build
            plate and nothing in the way inside the printer.
          </div>
        </div>
        <button className="btn" disabled={busy !== null || printing || full.length === 0} title={printing ? "Not while the printer is busy" : undefined} onClick={() => props.start(full)}>
          {busy === "calibrate" ? "Starting…" : "Full calibration"}
        </button>
      </div>
      {status.calibrations.map((step) => (
        <div className="field" key={step}>
          <div className="field-label">
            <span>{CALIBRATION_WORDS[step].label}</span>
            <span className="sub">{CALIBRATION_WORDS[step].about}</span>
          </div>
          <div className="field-control">
            <Switch
              checked={chosen.includes(step)}
              disabled={busy !== null || printing}
              label={chosen.includes(step) ? "Chosen" : "Not chosen"}
              onChange={(on) => setChosen((all) => (on ? [...all, step] : all.filter((s) => s !== step)))}
            />
          </div>
        </div>
      ))}
      <div className="spread">
        <span className="sub">
          {printing
            ? "Calibrations are not started while the printer is busy."
            : picked.length === 0
              ? "Choose the steps you want, or press Full calibration."
              : `${picked.length} step${picked.length === 1 ? "" : "s"} chosen.`}
        </span>
        <button className="btn small" disabled={busy !== null || printing || picked.length === 0} onClick={() => props.start(picked)}>
          Start the chosen steps
        </button>
      </div>
    </section>
  );
}

export function Printer() {
  const { data: status, setData, error } = useLive("printer.status", "printer.getStatus");
  const { busy, run } = useAction();
  const { confirm, element: confirmDialog } = useConfirm();
  const unit = useTempUnit();
  const [collecting, setCollecting] = useState(false);
  const [queue, setQueue] = useState<Queued[]>([]);
  const [lastRun, setLastRun] = useState<{ labels: string[]; result: PrinterQueueResult } | null>(null);
  /** Which spool each file sliced on this page was sliced for, so its start is filled in with the same one. */
  const [slicedFor, setSlicedFor] = useState<Record<string, string>>({});

  const online = status?.connection === "online";
  const state = status?.state ?? null;
  const printing = state === "RUNNING" || state === "PAUSE" || state === "PREPARE" || state === "SLICING";

  /** Runs something that is never queued (forgetting the printer). */
  const direct = async (key: string, method: string, params?: unknown, success?: string) => {
    const s = await run(key, () => call<PrinterStatus>(method, params, 30000), success);
    if (s) setData(s);
  };

  const send: Send = async (key, label, method, args, success) => {
    if (collecting) {
      setQueue((q) => (q.length >= 20 ? q : [...q, { label, method: method.replace("printer.", ""), args }]));
      return;
    }
    await direct(key, method, args, success);
  };

  const runQueue = async () => {
    const labels = queue.map((q) => q.label);
    const steps = queue.map(({ method, args }) => ({ method, args }));
    // Each step waits for the printer's own answer, so a full queue can take a while.
    const result = await run("queue", () => call<PrinterQueueResult>("printer.runQueue", { steps }, 180000));
    if (!result) return;
    setData(result.status);
    setLastRun({ labels, result });
    setQueue([]);
  };

  const stop = async () => {
    const ok = await confirm({
      title: "Stop this print?",
      body: "The printer cancels the print. It cannot be picked up again where it stopped.",
      confirmLabel: collecting ? "Add to the queue" : "Stop the print",
      danger: true,
    });
    if (ok) await send("stop", "Stop the print", "printer.stop", undefined, "The printer is stopping the print.");
  };

  const home = async () => {
    const ok = await confirm({
      title: "Home the printer?",
      body: "The print head and the bed move to their start positions. Take any finished print off the plate first, and make sure nothing is in the way inside the printer.",
      confirmLabel: collecting ? "Add to the queue" : "Home now",
    });
    if (ok) await send("home", "Home all axes", "printer.home", undefined, "The printer is homing.");
  };

  /** Bumped when a fan change is called off, so its slider goes back to what the fan is really doing. */
  const [fanReset, setFanReset] = useState(0);

  /** Fans and air may be changed during a print, once the user has agreed. Null when they said no. */
  const agreedDuringPrint = async (what: string): Promise<{ duringPrint?: true } | null> => {
    if (!printing) return {};
    const ok = await confirm({
      title: `Change ${what} during the print?`,
      body: "Changing it while the printer is printing can affect how the print comes out.",
      confirmLabel: collecting ? "Add to the queue" : "Change anyway",
    });
    return ok ? { duringPrint: true } : null;
  };

  const setFan = async (fan: PrinterFan, percent: number) => {
    const agreed = await agreedDuringPrint(`the ${fan.name.toLowerCase()}`);
    if (!agreed) {
      setFanReset((n) => n + 1);
      return;
    }
    await send(`fan-${fan.id}`, `Set the ${fan.name.toLowerCase()} to ${percent === 0 ? "off" : `${percent}%`}`, "printer.setFan", { fan: fan.id, percent, ...agreed });
  };

  const setAirMode = async (mode: "cooling" | "heating") => {
    const agreed = await agreedDuringPrint("the air mode");
    if (agreed) await send("air", `Switch the air to ${mode}`, "printer.setAirMode", { mode, ...agreed }, `The printer's air is set for ${mode}.`);
  };

  const setAirFilter = async (on: boolean) => {
    const agreed = await agreedDuringPrint("the air filter");
    if (agreed) await send("air", `Switch the air filter ${on ? "on" : "off"}`, "printer.setAirFilter", { on, ...agreed });
  };

  const calibrate = async (steps: PrinterCalibration[]) => {
    if (steps.length === 0) return;
    const names = steps.map((s) => CALIBRATION_WORDS[s].label.toLowerCase()).join(", ");
    const ok = await confirm({
      title: "Start this calibration?",
      body:
        `The printer will run: ${names}. The print head and the bed move and heat up by themselves, and it can take a good while. ` +
        "Take any finished print off the plate first, and make sure nothing is in the way inside the printer." +
        (steps.includes("highTempBed") ? " For the high-temperature bed levelling, unload the filament from the nozzles first." : ""),
      confirmLabel: "Start calibration",
    });
    // Never queued: the printer runs a calibration as a job of its own.
    if (ok) await direct("calibrate", "printer.startCalibration", { steps }, "The printer is calibrating.");
  };

  const forget = async () => {
    const ok = await confirm({
      title: "Forget this printer?",
      body: "RigControl disconnects from the printer and removes its address and access code. The printer itself is not changed.",
      confirmLabel: "Forget",
    });
    if (ok) await direct("forget", "printer.forget");
  };

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>3D printer</h1>
          <p>
            {status?.paired
              ? `${status.name} at ${status.address}`
              : "See what your Bambu Lab printer is doing and switch its light, without leaving your desk."}
          </p>
        </div>
        {status?.paired && (
          <span className={`badge ${online ? "ok" : status.connection === "connecting" ? "" : "warn"}`} style={{ marginLeft: 0 }}>
            {online ? "Connected" : status.connection === "connecting" ? "Connecting…" : status.connection === "refused" ? "Needs pairing again" : "Not reachable"}
          </span>
        )}
      </div>

      {!status && !error && <Loading what="the printer" />}
      {!status && error && (
        <Notice tone="warn" title="The 3D printer part is not answering">
          {error}
        </Notice>
      )}

      {status && !status.paired && <PairForm onPaired={setData} />}

      {status?.paired && status.connection === "offline" && (
        <Notice tone="warn" title="The printer can't be reached">
          {status.message ?? "It may be switched off."} RigControl keeps trying by itself. If the printer got a new address, forget it below and connect it
          again.
        </Notice>
      )}
      {status?.paired && status.connection === "refused" && (
        <Notice tone="error" title="The printer has to be connected again">
          {status.message} Forget it below, then connect it again with the address and access code on its screen.
        </Notice>
      )}

      {status?.paired && online && !state && <Loading what="the printer" />}

      {status?.paired && online && state && (
        <>
          <section className="panel" aria-label="What the printer is doing">
            <div className="panel-head">
              <div>
                <h2>{STATE_WORDS[state] ?? state}</h2>
                {status.job && <div className="sub">{status.job}</div>}
                {status.stage && <div className="sub">{status.stage}</div>}
              </div>
              <div className="row">
                {printing && state === "PAUSE" && (
                  <button className="btn" disabled={busy !== null} onClick={() => void send("resume", "Resume the print", "printer.resume", undefined, "The printer is carrying on.")}>
                    {busy === "resume" ? "Resuming…" : "Resume"}
                  </button>
                )}
                {printing && state !== "PAUSE" && (
                  <button className="btn" disabled={busy !== null || state !== "RUNNING"} onClick={() => void send("pause", "Pause the print", "printer.pause", undefined, "The printer is pausing.")}>
                    {busy === "pause" ? "Pausing…" : "Pause"}
                  </button>
                )}
                {printing && (
                  <button className="btn danger" disabled={busy !== null} onClick={() => void stop()}>
                    {busy === "stop" ? "Stopping…" : "Stop"}
                  </button>
                )}
                {!printing && (
                  <button className="btn" disabled={busy !== null} onClick={() => void home()}>
                    {busy === "home" ? "Homing…" : "Home all axes"}
                  </button>
                )}
              </div>
            </div>
            {status.errorCode && (
              <Notice tone="error" title={`The printer reports a problem (code ${status.errorCode})`}>
                Its own screen says what it is and what to do.
              </Notice>
            )}
            <div className="meters">
              <Meter
                label="Progress"
                value={status.percent === null ? "–" : String(status.percent)}
                unit="%"
                fraction={(status.percent ?? 0) / 100}
                detail={status.layer !== null && status.totalLayers ? `layer ${status.layer} of ${status.totalLayers}` : undefined}
              />
              {status.temps.map((t) => (
                <TempMeter key={t.name} t={t} unit={unit} />
              ))}
            </div>
            {status.minutesLeft !== null && <div className="sub">Time left: {timeLeft(status.minutesLeft)}</div>}
            <div className="sub">
              Apart from the light, the printer only takes these controls while Developer Mode is switched on (Settings &gt; LAN Only on its screen), which
              also turns off Bambu's own cloud features. Without it the printer refuses and RigControl tells you so.
            </div>
          </section>

          {status.camera && <CameraPanel />}

          {(status.nozzles.length > 0 || status.bedMaxC !== null || status.chamberMaxC !== null || status.fans.length > 0 || status.lightOn !== null) && (
            <section className="panel" aria-label="Heating and cooling">
              <div className="panel-head">
                <h2>Heating and cooling</h2>
              </div>
              {status.nozzles.map((n) => (
                <HeatRow
                  key={`nozzle-${n.id}`}
                  label={n.name}
                  now={status.temps.find((t) => t.name === n.name)}
                  maxC={n.maxC}
                  startC={220}
                  unit={unit}
                  busy={busy}
                  printing={printing}
                  onSet={(tempC) =>
                    void send(`nozzle-${n.id}`, `Heat the ${n.name.toLowerCase()} to ${shownTemp(tempC, unit)}`, "printer.setNozzleTarget", { nozzle: n.id, tempC }, `The ${n.name.toLowerCase()} target is set.`)
                  }
                  onOff={() => void send(`nozzle-${n.id}`, `Switch the ${n.name.toLowerCase()} heating off`, "printer.setNozzleTarget", { nozzle: n.id, tempC: 0 }, `The ${n.name.toLowerCase()} heating is off.`)}
                />
              ))}
              {status.bedMaxC !== null && (
                <HeatRow
                  label="Bed"
                  now={status.temps.find((t) => t.name === "Bed")}
                  maxC={status.bedMaxC}
                  startC={60}
                  unit={unit}
                  busy={busy}
                  printing={printing}
                  onSet={(tempC) => void send("bed", `Heat the bed to ${shownTemp(tempC, unit)}`, "printer.setBedTarget", { tempC }, "The bed target is set.")}
                  onOff={() => void send("bed", "Switch the bed heating off", "printer.setBedTarget", { tempC: 0 }, "The bed heating is off.")}
                />
              )}
              {status.chamberMinC !== null && status.chamberMaxC !== null && <ChamberRow status={status} unit={unit} busy={busy} send={send} />}
              {status.air && (
                <div className="field">
                  <div className="field-label">
                    <span>Air mode</span>
                    <span className="sub">
                      {status.air.mode === "heating"
                        ? "Heating: keeps the warmth in and circulates the air, for ABS, ASA, PC and PA."
                        : status.air.mode === "cooling"
                          ? "Cooling: moves fresh air through the chamber, for PLA, PETG and TPU."
                          : "The printer is in an air mode of its own."}
                    </span>
                  </div>
                  <div className="field-control">
                    <Segmented
                      label="Air mode"
                      value={status.air.mode ?? ("" as "cooling" | "heating")}
                      disabled={busy !== null}
                      options={status.air.modes.map((m) => ({ value: m, label: m === "cooling" ? "Cooling" : "Heating" }))}
                      onChange={(m) => {
                        if (m !== status.air?.mode) void setAirMode(m);
                      }}
                    />
                  </div>
                </div>
              )}
              {status.air && status.air.filter !== null && (
                <div className="field">
                  <div className="field-label">
                    <span>Air filter</span>
                    <span className="sub">Turns one fan to filtering the chamber air. That fan then cools less.</span>
                  </div>
                  <div className="field-control">
                    <Switch checked={status.air.filter} disabled={busy !== null} label={status.air.filter ? "On" : "Off"} onChange={(on) => void setAirFilter(on)} />
                  </div>
                </div>
              )}
              {status.fans.map((f) => (
                <FanRow key={`fan-${f.id}-${fanReset}`} fan={f} busy={busy} onSet={(percent) => void setFan(f, percent)} />
              ))}
              {status.lightOn !== null && (
                <div className="field">
                  <div className="field-label">
                    <span>Chamber light</span>
                    <span className="sub">The light inside the printer.</span>
                  </div>
                  <div className="field-control">
                    <Switch
                      checked={status.lightOn}
                      disabled={busy !== null}
                      label={status.lightOn ? "On" : "Off"}
                      onChange={(on) => void send("light", `Switch the light ${on ? "on" : "off"}`, "printer.setLight", { on })}
                    />
                  </div>
                </div>
              )}
            </section>
          )}

          {status.calibrations.length > 0 && <CalibrationPanel status={status} busy={busy} printing={printing} start={(steps) => void calibrate(steps)} />}

          {status.ams.length > 0 && (
            <section className="panel" aria-label="Filament">
              <div className="panel-head">
                <h2>Filament</h2>
              </div>
              {status.ams.map((a) => (
                <AmsRow key={a.unit} a={a} unit={unit} busy={busy} printing={printing} send={send} />
              ))}
            </section>
          )}

          <section className="panel" aria-label="Print jobs">
            <div className="panel-head">
              <h2>Print jobs</h2>
            </div>
            <SendJob
              status={status}
              busy={busy}
              run={run}
              onSent={() => void call<PrinterStatus>("printer.getStatus").then(setData).catch(() => {})}
              onSliced={(name, slotKey) => setSlicedFor((all) => ({ ...all, [name]: slotKey }))}
            />
            {status.jobs.map((j) => (
              <JobRow
                key={j.name}
                job={j}
                status={status}
                busy={busy}
                printing={printing}
                slicedFor={slicedFor[j.name]}
                run={(key, method, params, success) => direct(key, method, params, success)}
                confirm={confirm}
              />
            ))}
          </section>

          <section className="panel" aria-label="Queue">
            <div className="panel-head">
              <div>
                <h2>Several things in a row</h2>
                <div className="sub">
                  Switch this on and the buttons above add their step here instead of sending it. Run sends the steps one after another, each waiting for
                  the printer's answer, and stops at the first one the printer refuses.
                </div>
              </div>
              <Switch checked={collecting} disabled={busy !== null} label={collecting ? "Collecting steps" : "Off"} onChange={setCollecting} />
            </div>
            {queue.length > 0 && (
              <ol style={{ margin: 0, paddingLeft: 22 }}>
                {queue.map((q, i) => (
                  <li key={i} style={{ padding: "3px 0" }}>
                    {q.label}{" "}
                    <button className="btn small" style={{ marginLeft: 8 }} disabled={busy !== null} aria-label={`Remove step ${i + 1}`} onClick={() => setQueue((all) => all.filter((_, n) => n !== i))}>
                      Remove
                    </button>
                  </li>
                ))}
              </ol>
            )}
            {(collecting || queue.length > 0) && (
              <div className="spread">
                <span className="sub">{queue.length === 0 ? "No steps yet. Press a button above to add one." : `${queue.length} of 20 steps.`}</span>
                <div className="row">
                  <button className="btn small" disabled={busy !== null || queue.length === 0} onClick={() => setQueue([])}>
                    Clear
                  </button>
                  <button className="btn small primary" disabled={busy !== null || queue.length === 0} onClick={() => void runQueue()}>
                    {busy === "queue" ? "Running…" : "Run"}
                  </button>
                </div>
              </div>
            )}
            {lastRun && (
              <div>
                <div className="sub">Last run:</div>
                <ol style={{ margin: 0, paddingLeft: 22 }}>
                  {lastRun.result.steps.map((s, i) => (
                    <li key={i} style={{ padding: "3px 0" }}>
                      {lastRun.labels[i] ?? s.method}
                      <span className={`badge ${s.outcome === "done" ? "ok" : s.outcome === "failed" ? "warn" : ""}`}>
                        {s.outcome === "done" ? "Done" : s.outcome === "failed" ? "Failed" : "Not sent"}
                      </span>
                      {s.message && <div className="sub">{s.message}</div>}
                    </li>
                  ))}
                </ol>
              </div>
            )}
          </section>
        </>
      )}

      {status?.paired && (
        <section className="panel">
          <div className="spread">
            <span className="sub">
              {[status.firmware ? `Firmware ${status.firmware}` : null, status.wifiSignal ? `Wi-Fi ${status.wifiSignal}` : null, "Connected directly, not through Bambu's cloud"]
                .filter(Boolean)
                .join(" · ")}
            </span>
            <button className="btn small" disabled={busy !== null} onClick={() => void forget()}>
              Forget this printer
            </button>
          </div>
        </section>
      )}

      {confirmDialog}
    </div>
  );
}
