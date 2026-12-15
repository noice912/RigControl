// Development-only fake backend, used when the UI runs in a normal browser (npm run dev).
// It is never used inside RigControl.exe. Values imitate this PC so layouts can be judged honestly.
import { RpcError } from "./bridge";
import { evaluateCurve, presetCurve } from "./curve";
import type {
  AppSettings,
  CoolingDevice,
  CoolingStatus,
  CpuPower,
  CpuPowerSetting,
  Display,
  DriverProfile,
  DriverSetting,
  FanControl,
  FirstRunInfo,
  HealthFinding,
  HealthReport,
  LightingStatus,
  NetworkLight,
  NetworkLightControls,
  NetworkLights,
  ModuleInfo,
  NvidiaOverclock,
  NvidiaPower,
  PrinterStatus,
  Scene,
  SensorSnapshot,
} from "./types";

const jitter = (base: number, spread: number) =>
  Math.round((base + (Math.random() - 0.5) * spread) * 10) / 10;

let driversChecked = false;
let captureStatus: any = {
  available: true,
  problem: null,
  recording: false,
  recordingSince: null,
  recordingFile: null,
  replayRunning: false,
  lastSaved: null,
  hotkeyProblems: [],
  settings: {
    folder: "C:\\Users\\You\\Videos\\RigControl",
    fps: 60,
    bitrateMbps: 30,
    codec: "h264",
    display: 0,
    systemAudio: true,
    replayEnabled: false,
    replaySeconds: 60,
    overlayStats: false,
    recordHotkey: "Alt+F9",
    replayHotkey: "Alt+F10",
    overlayHotkey: "Alt+R",
  },
};

let radioStatus: any = {
  enabled: false, state: "off", problem: null, now: null, sound: false, learnedCount: 2,
  lyrics: { enabled: false, state: "off", detail: null, lastHeard: null },
};
let radioSongs: any[] = [
  { id: 1, title: "Night Drive", artist: "Sample Band", album: "", durationSeconds: null, learnedAt: "2026-11-27T20:00:00Z" },
  { id: 2, title: "City Lights", artist: "Another Band", album: "Radio Hits", durationSeconds: null, learnedAt: "2026-11-27T20:10:00Z" },
];

let listenStatus: any = {
  enabled: false,
  state: "off",
  inputName: null,
  outputName: null,
  level: 0,
  problem: null,
  settings: { enabled: false, inputId: null, outputId: null, gainPercent: 500, latencyMs: 30 },
};
const listenDevices = {
  inputs: [
    { id: "in-card", name: "Digital Audio Interface (USB Digital Audio)", captureCard: true, isDefault: false },
    { id: "in-mic", name: "Microphone (Realtek USB Audio)", captureCard: false, isDefault: false },
  ],
  outputs: [
    { id: "out-hp", name: "Headphones (Realtek USB Audio)", captureCard: false, isDefault: true },
    { id: "out-tv", name: "LG TV (NVIDIA High Definition Audio)", captureCard: false, isDefault: false },
  ],
};
let phoneSpeakerStatus: any = {
  enabled: false,
  state: "off",
  phoneName: null,
  outputName: null,
  problem: null,
  settings: { enabled: false, phoneId: null },
};
const phoneSpeakerPhones = [{ id: "phone-1", name: "iPhone" }];
let phoneLogStatus: any = {
  enabled: false,
  state: "off",
  message: null,
  outputName: null,
  device: null,
  folder: "C:\\Users\\You\\Documents\\Phone transcripts",
  lastLines: [],
  settings: { enabled: false, language: "en" },
};
const phoneLogSample = [
  "This is what the text log looks like once the phone plays something.",
  "Each piece of speech is added as it is heard.",
  "After twenty seconds without speech, the file starts a new paragraph.",
];
function refreshListen() {
  const s = listenStatus.settings;
  const input = s.inputId ? listenDevices.inputs.find((d) => d.id === s.inputId) : listenDevices.inputs[0];
  const output = s.outputId ? listenDevices.outputs.find((d) => d.id === s.outputId) : listenDevices.outputs[0];
  listenStatus = {
    ...listenStatus,
    enabled: s.enabled,
    state: s.enabled ? "running" : "off",
    inputName: s.enabled ? (input?.name ?? null) : null,
    outputName: s.enabled ? (output?.name ?? null) : null,
    level: 0,
  };
}

export function createMockBackend() {
  let settings: AppSettings = {
    minimizeToTray: true,
    startMinimized: false,
    startWithWindows: false,
    temperatureUnit: "F",
  };
  const blockedBy: string[] = ["NZXT CAM"];
  let camAutoStart = true;
  let liquid = 31.4;

  const kraken: CoolingDevice = {
    id: "kraken-1",
    name: "Kraken Elite",
    product: "NZXT Kraken Elite (2023)",
    firmware: "2.1.0",
    connected: true,
    liquidTempC: 31.4,
    channels: [
      {
        id: "pump",
        name: "Pump",
        kind: "pump",
        rpm: 2380,
        dutyPercent: 70,
        minDutyPercent: 20,
        curveTempRange: { min: 20, max: 59 },
        maxCurvePoints: 40,
        curveSource: "liquid",
        storedOnDevice: true,
        mode: "unknown",
        fixedDutyPercent: null,
        curve: null,
      },
      {
        id: "fan",
        name: "Radiator fans",
        kind: "fan",
        rpm: 940,
        dutyPercent: 45,
        minDutyPercent: 0,
        curveTempRange: { min: 20, max: 59 },
        maxCurvePoints: 40,
        curveSource: "liquid",
        storedOnDevice: true,
        mode: "unknown",
        fixedDutyPercent: null,
        curve: null,
      },
    ],
    lcd: { brightness: 70, orientation: 0 },
    notes: [],
    screen: {
      mode: "unset",
      layout: "single",
      primary: "cpuTemp",
      secondary: "gpuTemp",
      accent: "#8B5CF6",
      mediaName: null,
      live: false,
      problem: null,
      layouts: ["single", "dual", "triple"],
      sources: ["cpuTemp", "gpuTemp", "liquidTemp", "cpuLoad", "gpuLoad"],
      tertiary: "liquidTemp",
      backgroundName: null,
      url: null,
      modes: ["liquid", "infographic", "media", "clock", "visualizer", "web"],
    },
  };
  const controller: CoolingDevice = {
    id: "smart-2011",
    name: "RGB & Fan Controller",
    product: "NZXT RGB & Fan Controller (3+6)",
    firmware: "1.7",
    connected: true,
    liquidTempC: null,
    channels: [1, 2, 3].map((i) => ({
      id: `fan${i}`,
      name: `Case fan ${i}`,
      kind: "fan" as const,
      rpm: i === 3 ? 0 : 820 + i * 15,
      dutyPercent: 40,
      minDutyPercent: 25,
      curveTempRange: null,
      maxCurvePoints: null,
      curveSource: null,
      storedOnDevice: false,
      mode: "unknown" as const,
      fixedDutyPercent: null,
      curve: null,
    })),
    lcd: null,
    notes: [
      "Runs fixed speeds. The two NZXT RGB Controllers (lighting only) are on the Lighting page.",
    ],
  };

  const coolingStatus = (): CoolingStatus => ({
    blockedBy: [...blockedBy],
    cam: {
      appRunning: blockedBy.length > 0,
      serviceRunning: blockedBy.length > 0,
      startsWithWindows: camAutoStart,
    },
    devices: [kraken, controller].map((d) => ({
      ...d,
      liquidTempC:
        d.id === "kraken-1" ? (blockedBy.length ? null : liquid) : null,
      channels: d.channels.map((c) => ({
        ...c,
        rpm:
          c.rpm === 0
            ? 0
            : c.rpm !== null
              ? Math.round(c.rpm + (Math.random() - 0.5) * 30)
              : null,
      })),
    })),
  });

  const fanControls: FanControl[] = [
    {
      id: "lpc/0",
      name: "CPU fan",
      rpmSensorId: "fan/0",
      mode: "auto",
      dutyPercent: null,
      curve: null,
      minDutyPercent: 20,
      canControl: true,
      reason: null,
    },
    {
      id: "lpc/1",
      name: "Chassis fan 1",
      rpmSensorId: "fan/1",
      mode: "auto",
      dutyPercent: null,
      curve: null,
      minDutyPercent: 20,
      canControl: true,
      reason: null,
    },
    {
      id: "lpc/2",
      name: "Chassis fan 2",
      rpmSensorId: "fan/2",
      mode: "auto",
      dutyPercent: null,
      curve: null,
      minDutyPercent: 20,
      canControl: true,
      reason: null,
    },
    {
      id: "lpc/4",
      name: "AIO pump",
      rpmSensorId: "fan/4",
      mode: "auto",
      dutyPercent: null,
      curve: null,
      minDutyPercent: 100,
      canControl: false,
      reason:
        "Pump headers are never controlled from software, so the pump can't be slowed by mistake.",
    },
  ];

  const snapshot = (): SensorSnapshot => ({
    time: new Date().toISOString(),
    elevated: false,
    cpu: {
      name: "13th Gen Intel Core i9-13900KF",
      packageTempC: jitter(47, 6),
      coreMaxTempC: jitter(52, 8),
      loadPercent: jitter(9, 8),
      powerW: jitter(41, 10),
      clockMHz: jitter(4900, 300),
    },
    gpu: {
      name: "NVIDIA GeForce RTX 4070 Ti",
      tempC: jitter(41, 2),
      hotspotTempC: jitter(50, 2),
      loadPercent: jitter(6, 6),
      powerW: jitter(28, 6),
      coreClockMHz: 210,
      memoryClockMHz: 405,
      fanPercent: 0,
      fanRpm: 0,
      vramUsedMB: 1840,
      vramTotalMB: 12282,
    },
    memory: { usedGB: jitter(17.6, 0.4), totalGB: 63.8, loadPercent: 27.6 },
    board: {
      name: "ASUS ROG STRIX Z790-A GAMING WIFI II",
      superIo: "Nuvoton NCT6798D",
    },
    temperatures: [
      {
        id: "cpu/pkg",
        name: "CPU package",
        hardware: "Processor",
        value: jitter(47, 6),
      },
      {
        id: "gpu/core",
        name: "GPU core",
        hardware: "Graphics",
        value: jitter(41, 2),
      },
      {
        id: "lpc/t1",
        name: "Motherboard",
        hardware: "Motherboard",
        value: jitter(33, 1),
      },
    ],
    fans: [
      {
        id: "fan/0",
        name: "CPU fan",
        hardware: "Motherboard",
        rpm: 0,
        controlId: "lpc/0",
      },
      {
        id: "fan/1",
        name: "Chassis fan 1",
        hardware: "Motherboard",
        rpm: Math.round(jitter(760, 20)),
        controlId: "lpc/1",
      },
      {
        id: "fan/2",
        name: "Chassis fan 2",
        hardware: "Motherboard",
        rpm: 0,
        controlId: "lpc/2",
      },
      {
        id: "fan/4",
        name: "AIO pump",
        hardware: "Motherboard",
        rpm: Math.round(jitter(2380, 20)),
        controlId: "lpc/4",
      },
    ],
    notes: [
      "Run RigControl as administrator to read processor temperatures and motherboard fans. The values shown are estimates from Windows.",
    ],
  });

  const modules: ModuleInfo[] = [
    {
      name: "sensors",
      displayName: "Sensors and motherboard fans",
      state: "degraded",
      message:
        "Running without administrator rights: processor temperatures and motherboard fans need it.",
    },
    {
      name: "nvidia",
      displayName: "NVIDIA graphics",
      state: "ready",
      message: null,
    },
    {
      name: "cooling",
      displayName: "NZXT cooling",
      state: "degraded",
      message: "NZXT CAM is running, so cooling is read-only.",
    },
    {
      name: "lighting",
      displayName: "Lighting (OpenRGB)",
      state: "degraded",
      message: "OpenRGB is not installed.",
    },
    { name: "cpu", displayName: "Processor", state: "ready", message: null },
    { name: "printer", displayName: "3D printer", state: "ready", message: null },
  ];

  // ---- 3D printer: nothing paired until "Connect" is pressed in the preview
  const printerNotPaired: PrinterStatus = {
    paired: false,
    name: "",
    address: "",
    connection: "notPaired",
    message: null,
    firmware: null,
    state: null,
    job: null,
    percent: null,
    minutesLeft: null,
    layer: null,
    totalLayers: null,
    temps: [],
    lightOn: null,
    errorCode: null,
    wifiSignal: null,
    ams: [],
    chamberMinC: null,
    chamberMaxC: null,
    jobs: [],
    updatedAt: null,
    nozzles: [],
    bedMaxC: null,
    fans: [],
    air: null,
    calibrations: [],
    stage: null,
    camera: false,
  };
  /** A drawn stand-in for the camera's picture, with the time on it so the preview can be seen to refresh. */
  const printerMockPicture = (): string | null => {
    const canvas = document.createElement("canvas");
    canvas.width = 480;
    canvas.height = 270;
    const g = canvas.getContext("2d");
    if (!g) return null;
    g.fillStyle = "#1b222b";
    g.fillRect(0, 0, 480, 270);
    g.fillStyle = "#6b5a3a";
    g.fillRect(40, 150, 400, 90);
    g.fillStyle = "#e8edf2";
    g.font = "16px sans-serif";
    g.fillText("Preview camera  " + new Date().toLocaleTimeString(), 40, 60);
    return canvas.toDataURL("image/jpeg", 0.7).split(",")[1] ?? null;
  };
  /** Which fans each air mode lets the user set, keeps off, or runs by itself (as a real H2C reports them). */
  const printerFanModes = (mode: "cooling" | "heating" | null, fans: PrinterStatus["fans"]): PrinterStatus["fans"] =>
    fans.map((f) => ({
      ...f,
      mode: mode === "heating" ? (f.id === 1 ? "set" : f.id === 6 ? "auto" : "off") : f.id === 6 ? "off" : "set",
      percent: mode === "heating" && (f.id === 2 || f.id === 3) ? 0 : f.percent,
    }));
  /** What the preview "finds" in whatever file is chosen. */
  const printerMockJob: PrinterStatus["jobs"][number] = {
    name: "Cable clip x4.gcode.3mf",
    sizeMB: 3.4,
    plates: [
      {
        plate: 1,
        minutes: 91,
        filaments: [
          { id: 1, type: "PLA", color: "#D02727", grams: 12.6, nozzle: null },
          { id: 2, type: "PETG-CF", color: "#16B08E", grams: 10.5, nozzle: null },
        ],
      },
      { plate: 2, minutes: 40, filaments: [{ id: 3, type: "ABS", color: "#222222", grams: 31, nozzle: null }] },
    ],
    onPrinter: false,
  };
  let printerStatus: PrinterStatus = printerNotPaired;
  /** One of the printer's controls, as the real module answers it (limits included). */
  const printerAct = (method: string, params: any): void => {
    if (printerStatus.connection !== "online") throw new RpcError("unavailable", "The printer isn't connected right now.");
    const printing = ["RUNNING", "PAUSE", "PREPARE"].includes(printerStatus.state ?? "");
    const unitOf = () => {
      const a = printerStatus.ams.find((x) => x.unit === params?.unit);
      if (!a) throw new RpcError("invalidArgs", "The printer has no filament unit with that number.");
      if (!a.canDry) throw new RpcError("unavailable", `AMS ${a.unit} (${a.name}) has no drying that RigControl can start.`);
      return a;
    };
    const setUnit = (unit: number, change: Partial<PrinterStatus["ams"][number]>) => {
      printerStatus = { ...printerStatus, ams: printerStatus.ams.map((x) => (x.unit === unit ? { ...x, ...change } : x)) };
    };
    switch (method) {
      case "setLight":
        printerStatus = { ...printerStatus, lightOn: !!params?.on };
        return;
      case "pause":
      case "resume":
        printerStatus = { ...printerStatus, state: method === "pause" ? "PAUSE" : "RUNNING" };
        return;
      case "stop":
        printerStatus = { ...printerStatus, state: "FAILED", minutesLeft: null };
        return;
      case "setChamberTarget": {
        const t = Math.round(Number(params?.tempC));
        if (t !== 0 && (t < 40 || t > 65)) throw new RpcError("unsafe", "The chamber can be set from 40 to 65 °C, or to 0 for off.");
        printerStatus = { ...printerStatus, temps: printerStatus.temps.map((x) => (x.name === "Chamber" ? { ...x, targetC: t === 0 ? null : t } : x)) };
        return;
      }
      case "startDrying": {
        const a = unitOf();
        if (printing) throw new RpcError("unsafe", "Drying is not started while a print is running, so the filament in use is never heated.");
        const t = Math.round(Number(params?.tempC));
        if (t < a.dryMinC! || t > a.dryMaxC!) throw new RpcError("unsafe", `AMS ${a.unit} (${a.name}) dries between ${a.dryMinC} and ${a.dryMaxC} °C.`);
        setUnit(a.unit, { dryMinutesLeft: Number(params?.hours) * 60, dryTargetC: t });
        return;
      }
      case "stopDrying":
        setUnit(unitOf().unit, { dryMinutesLeft: null, dryTargetC: null });
        return;
      case "home":
        if (printing) throw new RpcError("unsafe", "The printer is not homed while a print is running.");
        return;
      case "setNozzleTarget":
      case "setBedTarget": {
        const nozzle = method === "setNozzleTarget" ? printerStatus.nozzles.find((n) => n.id === (params?.nozzle ?? 0)) : undefined;
        if (method === "setNozzleTarget" && !nozzle) throw new RpcError("invalidArgs", "The printer has no nozzle with that number.");
        const name = nozzle?.name ?? "Bed";
        const max = nozzle?.maxC ?? printerStatus.bedMaxC ?? 100;
        if (printing) throw new RpcError("unsafe", `The ${name.toLowerCase()}'s temperature is not changed while a print is running: the print sets it itself.`);
        const t = Math.round(Number(params?.tempC));
        if (!Number.isFinite(t)) throw new RpcError("invalidArgs", "Give a temperature in °C, or 0 for off.");
        if (t < 0 || t > max) throw new RpcError("unsafe", `The ${name.toLowerCase()} can be set up to ${max} °C, or to 0 for off.`);
        printerStatus = { ...printerStatus, temps: printerStatus.temps.map((x) => (x.name === name ? { ...x, targetC: t === 0 ? null : t } : x)) };
        return;
      }
      case "setFan": {
        const fan = printerStatus.fans.find((f) => f.id === params?.fan);
        if (!fan) throw new RpcError("invalidArgs", "The printer has no fan with that number.");
        if (fan.mode !== "set") throw new RpcError("unavailable", `The ${fan.name.toLowerCase()} cannot be set in the air mode the printer is in.`);
        if (printing && !params?.duringPrint) throw new RpcError("unsafe", "A print is running, and changing a fan now can spoil it. Confirm it to change it anyway.");
        const percent = Math.round(Number(params?.percent) / 10) * 10;
        printerStatus = { ...printerStatus, fans: printerStatus.fans.map((f) => (f.id === fan.id ? { ...f, percent } : f)) };
        return;
      }
      case "setAirMode": {
        const air = printerStatus.air;
        if (!air) throw new RpcError("unavailable", "This printer has no air modes that RigControl can switch.");
        if (!air.modes.includes(params?.mode)) throw new RpcError("invalidArgs", "Choose one of the printer's air modes: cooling, heating.");
        if (printing && !params?.duringPrint) throw new RpcError("unsafe", "A print is running, and changing the air mode now can spoil it. Confirm it to change it anyway.");
        printerStatus = {
          ...printerStatus,
          air: { ...air, mode: params.mode, filter: params.mode === "cooling" ? false : null },
          fans: printerFanModes(params.mode, printerStatus.fans),
        };
        return;
      }
      case "setAirFilter": {
        const air = printerStatus.air;
        if (!air || air.filter === null) throw new RpcError("unavailable", "The printer has no air filter switch in the mode it is in.");
        printerStatus = { ...printerStatus, air: { ...air, filter: !!params?.on } };
        return;
      }
      default:
        throw new RpcError("invalidArgs", `"${method}" is not something a queue can do.`);
    }
  };

  const cpuSetting = (
    key: CpuPowerSetting["key"],
    value: number,
    min: number,
    max: number,
    unit: string,
  ): CpuPowerSetting => ({
    key,
    available: true,
    ac: value,
    dc: value,
    min,
    max,
    zeroMeansNoLimit: key === "maxFrequencyMHz",
    unit,
    options:
      key === "boostMode"
        ? [
            "Off",
            "On",
            "Aggressive",
            "Efficient",
            "Efficient aggressive",
            "Aggressive at guaranteed",
            "Efficient aggressive at guaranteed",
          ].map((label, i) => ({ value: i, label }))
        : null,
    coreTypesDiffer: false,
    originalAc: null,
    originalDc: null,
  });
  const cpuPowerStock = (): CpuPower => ({
    available: true,
    problem: null,
    planId: "381b4222-f694-41f0-9685-ff5bb260df2e",
    planName: "Balanced",
    hasBattery: false,
    changed: false,
    changedPlans: [],
    settings: [
      cpuSetting("boostMode", 2, 0, 6, "choice"),
      cpuSetting("maxStatePercent", 100, 30, 100, "%"),
      cpuSetting("minStatePercent", 5, 0, 100, "%"),
      cpuSetting("maxFrequencyMHz", 0, 800, 10000, "MHz"),
      cpuSetting("minCoresPercent", 10, 0, 100, "%"),
    ],
  });
  let cpuPower = cpuPowerStock();

  const driverSettings: DriverSetting[] = [
    {
      key: "lowLatency",
      name: "Low latency mode",
      group: "Responsiveness",
      description:
        "Cuts input lag by limiting frames queued by the CPU. Ultra submits frames just in time.",
      kind: "enum",
      value: 0,
      defaultValue: 0,
      isDefault: true,
      options: [
        { value: 0, label: "Off" },
        { value: 1, label: "On" },
        { value: 2, label: "Ultra" },
      ],
      min: null,
      max: null,
      unit: null,
    },
    {
      key: "vsync",
      name: "Vertical sync",
      group: "Responsiveness",
      description: "Stops tearing by waiting for the display. Adds latency.",
      kind: "enum",
      value: 0x60925292,
      defaultValue: 0x60925292,
      isDefault: true,
      options: [
        { value: 0x60925292, label: "Let the game decide" },
        { value: 0x08416747, label: "Off" },
        { value: 0x47814940, label: "On" },
        { value: 0x18888888, label: "Fast" },
      ],
      min: null,
      max: null,
      unit: null,
    },
    {
      key: "maxFrameRate",
      name: "Max frame rate",
      group: "Responsiveness",
      description: "Caps frames per second. 0 means no cap.",
      kind: "number",
      value: 0,
      defaultValue: 0,
      isDefault: true,
      options: null,
      min: 0,
      max: 1000,
      unit: "fps",
    },
    {
      key: "powerMode",
      name: "Power management mode",
      group: "Performance",
      description:
        "Prefer maximum performance keeps clocks high, using more power at idle.",
      kind: "enum",
      value: 1,
      defaultValue: 0,
      isDefault: false,
      options: [
        { value: 0, label: "Normal" },
        { value: 1, label: "Prefer maximum performance" },
      ],
      min: null,
      max: null,
      unit: null,
    },
    {
      key: "textureQuality",
      name: "Texture filtering quality",
      group: "Image quality",
      description: "High performance trades a little sharpness for speed.",
      kind: "enum",
      value: 0,
      defaultValue: 0,
      isDefault: true,
      options: [
        { value: 20, label: "High quality" },
        { value: 0, label: "Quality" },
        { value: 10, label: "Performance" },
        { value: 20 + 0, label: "High performance" },
      ].filter((o, i, a) => a.findIndex((x) => x.value === o.value) === i),
      min: null,
      max: null,
      unit: null,
    },
    {
      key: "shaderCache",
      name: "Shader cache size",
      group: "Performance",
      description:
        "How much disk space compiled shaders may use. Bigger means fewer stutters.",
      kind: "enum",
      value: 0xffffffff,
      defaultValue: 0xffffffff,
      isDefault: true,
      options: [
        { value: 0xffffffff, label: "Driver default" },
        { value: 10240, label: "10 GB" },
        { value: 102400, label: "100 GB" },
        { value: 0, label: "Unlimited" },
      ],
      min: null,
      max: null,
      unit: null,
    },
  ];

  let overclock: NvidiaOverclock = {
    available: true,
    coreMHz: 225,
    coreMin: -500,
    coreMax: 300,
    memoryMHz: 0,
    memoryMin: -1000,
    memoryMax: 1500,
    canSet: true,
    reason: null,
    applyAtStart: false,
    notice: null,
  };
  let power: NvidiaPower = {
    powerW: 28,
    limitW: 285,
    defaultLimitW: 285,
    minLimitW: 150,
    maxLimitW: 300,
    canSet: false,
    reason: "Run RigControl as administrator to change the power limit.",
  };

  const displays: Display[] = [
    {
      id: "display-1",
      name: "LG UltraGear+",
      primary: true,
      width: 2560,
      height: 1440,
      refreshHz: 240,
      modes: [
        ...[240, 165, 144, 120, 60].map((hz) => ({
          width: 2560,
          height: 1440,
          refreshHz: hz,
        })),
        ...[240, 144, 60].map((hz) => ({
          width: 1920,
          height: 1080,
          refreshHz: hz,
        })),
      ],
      vibrance: { value: 50, min: 0, max: 100, defaultValue: 50 },
    },
  ];

  let lighting: LightingStatus = {
    openRgb: {
      installed: false,
      path: null,
      running: false,
      connected: false,
      port: 6742,
      version: null,
      message: null,
    },
    devices: [],
    conflicts: [],
  };
  const scenes: Scene[] = [];

  // ---- lights on the network (example addresses only)
  // What each brand can be told directly, with the same reasons the real providers give.
  const yes = { can: true, why: null };
  const netControls = (brand: string): NetworkLightControls => {
    if (brand === "leetdesk")
      return {
        power: yes,
        brightness: yes,
        readBack: yes,
        giveBack: yes,
        colour: {
          can: false,
          why: "LeetDesk publishes nothing about setting one colour on the desk, and the add-on RigControl follows only switches it on or off and sets its brightness. Effects can still colour it.",
        },
      };
    if (brand === "govee")
      return {
        power: yes,
        brightness: yes,
        colour: yes,
        readBack: {
          can: false,
          why: "A Govee light only answers on a fixed port of this PC, and RigControl doesn't wait for those answers when you change a light. So it can't show what the light shows now.",
        },
        giveBack: {
          can: false,
          why: "Without the light's answer RigControl can't know what it showed before, so it can't put that back. Pick a scene in the Govee Home app instead.",
        },
      };
    return {
      power: yes,
      brightness: yes,
      colour: yes,
      readBack: yes,
      giveBack: yes,
    };
  };
  /** A change by hand, as the real app makes it: black is off, a colour or brightness switches it on. */
  const changeNetLight = (
    l: NetworkLight,
    p: { on?: boolean; brightness?: number; color?: string },
  ): NetworkLight => {
    const c = l.controls ?? netControls(l.brand);
    const off = p.on === false || (p.color ?? "").toUpperCase() === "#000000";
    return {
      ...l,
      streaming: false,
      takenOver: l.takenOver || c.giveBack.can,
      on: c.readBack.can ? !off : null,
      brightness:
        c.readBack.can && !off ? (p.brightness ?? l.brightness) : l.brightness,
      color:
        c.readBack.can && !off && p.color ? p.color.toUpperCase() : l.color,
    };
  };
  let netLights: NetworkLights = {
    // The same words the real providers give (src/RigControl.Lighting/Network/Providers).
    brands: [
      {
        brand: "nanoleaf",
        name: "Nanoleaf",
        tested: true,
        notes:
          "Panels, Shapes and Lines. Every panel takes its own part of the picture. Tried on Nanoleaf Lines.",
        steps: [
          "Press Search for lights and wait for your Nanoleaf to show up.",
          "Hold the Nanoleaf's power button for 5 to 7 seconds, until its lights flash.",
          "Press Pair within 30 seconds.",
        ],
        returnsSecret: true,
        manualAddress: true,
        options: [],
        nothingFound:
          "No Nanoleaf answered on this network. Check it's on the same Wi-Fi or router as this PC, then search again.",
        maxFramesPerSecond: 10,
        canSearch: true,
        followsUnplaced: true,
      },
      {
        brand: "hue",
        name: "Philips Hue",
        tested: false,
        notes:
          "A Hue Bridge and its colour lights. Effects leave it alone until you place the bridge on the layout. Then every colour light in the bridge's entertainment area follows and is switched on while it does (with no entertainment area: every colour light on the bridge, in every room). The bridge's own switch, brightness and colour here change those same lights; Everything at once and Turn all lights off leave Hue alone. When the sync stops, each light goes back to how it was, on or off. Each light follows as one colour a few times a second. Gradient strips piece by piece and fast sync need Hue's Entertainment stream, which is not built yet. Built from open-source descriptions of the protocol; not yet tried on a real bridge.",
        steps: [
          "Press Search for lights and wait for your Hue Bridge to show up (or type the bridge's address).",
          "Press the round button on top of the Hue Bridge.",
          "Press Pair within 30 seconds.",
          "In the Hue app, make an entertainment area with the lights that should follow (Settings > Entertainment areas). Without one, every colour light on the bridge follows.",
          "To have the effects play on Hue: turn Per LED on and place the bridge on the Layout. Until then no effect touches a Hue light. Lights that follow are switched on, and go back to how they were when the sync stops.",
        ],
        returnsSecret: true,
        manualAddress: true,
        options: [],
        nothingFound:
          "No Hue Bridge answered on this network. Check it's plugged into the same router as this PC, or type its address (the Hue app shows it in the bridge's details).",
        maxFramesPerSecond: 5,
        canSearch: true,
        followsUnplaced: false,
      },
      {
        brand: "wled",
        name: "WLED",
        tested: false,
        notes:
          "Strips and matrices running WLED. Every LED takes its own part of the picture. Built from WLED's published protocol and not yet tried on a real device.",
        steps: [
          "The WLED must be on the same network as this PC.",
          "Press Search for lights, or type the WLED's address.",
          'If nothing lights up, open the WLED\'s own page, go to Config, then Sync Interfaces, and check that "Receive UDP realtime" is ticked.',
        ],
        returnsSecret: false,
        manualAddress: true,
        options: [],
        nothingFound:
          "No WLED answered the search. A WLED with an empty mDNS name doesn't announce itself: type its address instead.",
        maxFramesPerSecond: 30,
        canSearch: true,
        followsUnplaced: true,
      },
      {
        brand: "govee",
        name: "Govee",
        tested: false,
        notes:
          "Govee lights that have LAN Control in the Govee Home app. One colour for the whole light, or a colour per piece on lights that take Govee's Razer stream (not official; you choose the number of pieces when pairing). Built from the published protocol and open-source implementations; not yet tried on a real device. A scene or music mode that was running can't be seen over the network, so it is not put back when the sync stops: the light goes back to its last colour, brightness and on or off.",
        steps: [
          "Set the light up in the Govee Home phone app, on the same network as this PC.",
          "In Govee Home open the light, tap the settings (gear) icon and switch on LAN Control. It can take a few minutes to show up after first setup. Lights without that switch can't be used.",
          "Do that for every Govee light you want here.",
          "Press Search for lights. If Windows asks, allow RigControl on private networks.",
        ],
        returnsSecret: false,
        manualAddress: true,
        options: [
          {
            key: "segments",
            label: "How many separate colours along the light",
            choices: [
              { value: "1", label: "One colour for the whole light" },
              { value: "5", label: "5 colours along the light" },
              { value: "10", label: "10 colours along the light" },
              { value: "15", label: "15 colours along the light" },
              { value: "20", label: "20 colours along the light" },
              { value: "30", label: "30 colours along the light" },
            ],
            default: "1",
          },
        ],
        nothingFound:
          "No Govee light answered. Check LAN Control is switched on for it in the Govee Home app, and that no other program is using Govee's reply port (OpenRGB's Govee support, Razer Synapse, Home Assistant). Or type the light's address.",
        maxFramesPerSecond: 2,
        canSearch: true,
        followsUnplaced: true,
      },
      {
        brand: "yeelight",
        name: "Yeelight",
        tested: false,
        notes:
          "One colour for the whole light, plus the background light on models that have one. Built from Yeelight's published specification; not yet tried on a real light. Lights set up through Mi Home and some newer models have no LAN Control switch and can't be used. Anyone on your network can control a light that has LAN Control on.",
        steps: [
          "Set the light up in the Yeelight phone app, on the same network as this PC.",
          'Open the light in the app, open its settings and switch on "LAN Control" (older app versions call it "Developer mode"). It is a switch for each light. If the switch is missing, update the light\'s firmware.',
          "Press Search for lights, or type the light's address. If Windows asks, allow RigControl on private networks (the light connects back to this PC for fast updates).",
        ],
        returnsSecret: false,
        manualAddress: true,
        options: [],
        nothingFound:
          "No Yeelight answered. Check LAN Control is switched on for the light in the Yeelight app and that it's on the same network as this PC, then search again.",
        maxFramesPerSecond: 15,
        canSearch: true,
        followsUnplaced: true,
      },
      {
        brand: "cololight",
        name: "Cololight",
        tested: false,
        notes:
          "Cololight Hexagon (Pro), Strip and MIX. Not yet tried on a real light. The maker has no documentation for this: it is built from other people's recordings of what the phone app sends (pycololight, MIT). The whole light shows one colour. When the sync stops, what the light showed before is put back; some Strip effects may not come back exactly.",
        steps: [
          "Set the light up once in the Cololight or LifeSmart phone app, so it joins your Wi-Fi.",
          "Find its address in your router's list of devices. Giving it a fixed address there is a good idea.",
          "Type the address here and choose which kind of Cololight it is.",
        ],
        returnsSecret: false,
        manualAddress: true,
        options: [
          {
            key: "type",
            label: "Which Cololight",
            choices: [
              { value: "hexagon", label: "Hexagon (Pro)" },
              { value: "strip", label: "Strip" },
              { value: "mix", label: "MIX" },
            ],
            default: "hexagon",
          },
        ],
        nothingFound:
          "Cololight lights can't be searched for. Type the light's address.",
        maxFramesPerSecond: 2,
        canSearch: false,
        followsUnplaced: true,
      },
      {
        brand: "leetdesk",
        name: "LeetDesk Aura",
        tested: false,
        notes:
          "The light strip around a LeetDesk Aura desk, as one strip. Not yet tried on a real desk. How it is controlled comes from a third-party add-on last changed in 2024, not from LeetDesk, so current desks may behave differently.",
        steps: [
          "Set the desk up once in the LeetDesk phone app, so it is on your Wi-Fi.",
          "This PC must be on the same network as the desk.",
          "Press Search for lights, or type the desk's address.",
        ],
        returnsSecret: false,
        manualAddress: true,
        options: [],
        nothingFound:
          "No LeetDesk Aura answered the search. Type the desk's address instead. For a desk that can't be found, LeetDesk suggests holding the small button on the Aura controller for 25 seconds.",
        maxFramesPerSecond: 30,
        canSearch: true,
        followsUnplaced: true,
      },
    ],
    paired: [
      {
        id: "net|wled|a1b2c3d4e5f6",
        brand: "wled",
        brandName: "WLED",
        deviceId: "a1b2c3d4e5f6",
        name: "Desk strip",
        model: "WLED 0.15.0 (esp32)",
        address: "192.0.2.70",
        tested: false,
        kind: "strip",
        points: 60,
        pointName: "LED",
        placed: false,
        streaming: false,
        problem: null,
        note: null,
        controls: netControls("wled"),
        on: true,
        brightness: 60,
        color: "#FF8800",
        takenOver: false,
        joinsEverything: true,
        followsUnplaced: true,
      },
    ],
    found: [],
    scanning: false,
    scanProblems: [],
    scanStopped: false,
    scanFinished: [],
    notSupported: [
      {
        brand: "hue",
        name: "Philips Hue: gradient strips piece by piece, and fast sync",
        why: "Needs Hue's Entertainment stream, which is not built yet. Each Hue light follows as one colour, a few times a second. The key for it is already saved at pairing, so nothing has to be pressed again when it is added.",
      },
      {
        brand: "hue",
        name: "Philips Hue: choosing single lights or rooms here",
        why: "Which Hue lights follow is chosen in the Hue app: the lights of the bridge's entertainment area (the screen one when there are several). A bridge without an entertainment area follows with every colour light it has, in every room.",
      },
      {
        brand: "govee",
        name: 'Govee: lights without "LAN Control", and a colour per piece on every light',
        why: "Only Govee lights that show a LAN Control switch in the Govee Home app can be driven locally. Govee's own local protocol sets one colour for the whole light. A colour per piece uses an unofficial stream that only some lights take, and a light doesn't say how many pieces it has: you choose the number when pairing.",
      },
      {
        brand: "yeelight",
        name: 'Yeelight: lights without "LAN Control", and strips LED by LED',
        why: "Some newer Yeelight lights, and ones set up through Mi Home, have no LAN Control switch. Those can only be driven through Yeelight's cloud, which RigControl doesn't use. Each Yeelight is one colour (two with a background light); strips and cubes can't be driven LED by LED.",
      },
      {
        brand: "cololight",
        name: "Cololight: a colour per panel, and searching",
        why: "Nobody has worked out how to colour single Cololight panels over the network, so the whole light follows as one colour. There is no dependable way to search for one either: you type its address.",
      },
      {
        brand: "leetdesk",
        name: "LeetDesk Aura: anything beyond one plain strip",
        why: "LeetDesk publishes nothing about how the Aura is controlled. RigControl follows a public add-on from 2024, so newer desks may behave differently. Where each light sits along the desk isn't known: place the strip on the layout and use Run backwards if it runs the wrong way.",
      },
      {
        brand: "wled",
        name: "WLED: very long strips in one go, and pairing by name",
        why: "A strip longer than 489 LEDs is sent in several parts, so a very long strip can change part by part. A WLED is paired by its address, not by a name such as wled.local.",
      },
      {
        brand: "openrgb",
        name: "Fan hubs and light headers OpenRGB doesn't know",
        why: "Corsair Commander and Lighting Node, Thermaltake Riing, Lian Li Uni hubs, Razer's light strip controller and motherboard headers come through OpenRGB, and you set how many lights hang on each header under the device on this page. Hubs OpenRGB 1.1 doesn't know (such as Lian Li Uni Fan TL) don't show up. NZXT channels count their own lights and can't be set by hand. Of these, only NZXT and Razer have been tried on real hardware.",
      },
      {
        brand: "cloud",
        name: "Lights that only work through an account (Tuya / Smart Life, Wiz cloud scenes, TP-Link cloud)",
        why: "RigControl controls lights on your own network only. It never signs in to a cloud account.",
      },
    ],
  };
  const later = <T>(v: T, ms: number) =>
    new Promise<T>((r) => window.setTimeout(() => r(structuredClone(v)), ms));

  // ---- health and first-time setup
  let healthScannedAt = new Date().toISOString();
  let healthFindings: HealthFinding[] = [
    {
      id: "cooling.nzxt-cam",
      module: "cooling",
      name: "NZXT CAM",
      kind: "process",
      severity: "blocks",
      verified: true,
      fix: null,
      evidence: "NZXT CAM.exe is running.",
      whatItBreaks:
        "While NZXT CAM is open, RigControl can read your cooler but can't change its pump, fans or screen.",
      whatToDo:
        "Close NZXT CAM yourself when you want RigControl to run the cooler. RigControl never closes it for you.",
    },
    {
      id: "sensors.armoury-crate",
      module: "sensors",
      name: "Armoury Crate",
      kind: "service",
      severity: "warn",
      verified: true,
      fix: {
        label: "Close Armoury Crate",
        method: "sensors.closeArmouryCrate",
        args: null,
        confirm:
          "Close Armoury Crate and stop its background services? It can be opened again from the Start menu.",
      },
      whatItBreaks:
        "Armoury Crate also sets the motherboard fans, so fan speeds you choose here may be changed back.",
      whatToDo:
        "Close Armoury Crate, or leave the motherboard fans on automatic in RigControl.",
    },
    {
      id: "lighting.dynamic-lighting",
      module: "lighting",
      name: "Windows Dynamic Lighting",
      kind: "setting",
      severity: "warn",
      verified: true,
      fix: null,
      whatItBreaks:
        "Windows is also setting the colour of your lights, so they may flicker or change back.",
      whatToDo:
        'In Windows Settings open Personalisation, then Dynamic Lighting, and turn off "Use Dynamic Lighting on my devices".',
    },
    {
      id: "nvidia.afterburner",
      module: "nvidia",
      name: "MSI Afterburner",
      kind: "process",
      severity: "warn",
      verified: false,
      fix: null,
      whatItBreaks:
        "Afterburner sets the same graphics card clocks and fan speeds, so the last program to apply its settings wins.",
      whatToDo:
        "Use one of the two for overclocking. Close Afterburner, or leave the Graphics page on its defaults.",
    },
    {
      id: "capture.nvidia-overlay",
      module: "capture",
      name: "NVIDIA overlay shortcuts",
      kind: "process",
      severity: "info",
      verified: true,
      fix: null,
      whatItBreaks:
        "The NVIDIA overlay uses Alt+F9 and Alt+F10 too, so one key press may start a recording in both.",
      whatToDo:
        "Change the shortcuts on the Recording page, or turn the NVIDIA overlay off in the NVIDIA app.",
    },
    {
      id: "system.memory-integrity",
      module: "system",
      name: "Memory integrity is on",
      kind: "setting",
      severity: "info",
      verified: true,
      fix: null,
      whatItBreaks:
        "Nothing in RigControl. Some other tuning tools can't load their drivers while this Windows protection is on.",
      whatToDo:
        "Leave it on. RigControl never changes Windows security settings.",
    },
  ];
  const healthReport = (): HealthReport => ({
    scannedAt: healthScannedAt,
    findings: healthFindings,
    counts: {
      blocks: healthFindings.filter((f) => f.severity === "blocks").length,
      warn: healthFindings.filter((f) => f.severity === "warn").length,
      info: healthFindings.filter((f) => f.severity === "info").length,
    },
    system: {
      elevated: false,
      fastStartup: true,
      memoryIntegrity: true,
      driverBlocklist: true,
      controlledFolderAccess: null,
      pendingRestart: false,
      gameBarRecording: true,
      gameBarBackgroundRecording: false,
      gameBarLogoButton: true,
      gameMode: true,
      dynamicLighting: true,
      windowsUpdateDrivers: true,
      sessionCount: 1,
      otherSessionRunsRigControl: false,
    },
  });
  // The setup shows once per browser in the preview; "Go through first-time setup again" on the Health page reopens it.
  let firstRunDone = false;
  try {
    firstRunDone =
      window.localStorage.getItem("rigcontrol.mock.firstRunDone") === "1";
  } catch {
    // storage unavailable
  }
  let firstRunAutostart = false;
  // The preview pretends to run as administrator, so "Install and continue" can be tried; it installs nothing.
  let helpersInstalled = false;
  const firstRun = (): FirstRunInfo => ({
    done: firstRunDone,
    elevated: true,
    autostart: firstRunAutostart,
    restartSuggested: false,
    restartForAutostart: false,
    restartForEqualiser: false,
    otherUsersSignedIn: 0,
    accountIsAdministrator: true,
    otherAccount: false,
    programFolderOpen: true,
    hardware: [
      { label: "Processor", value: "Intel Core i7-13700K" },
      {
        label: "Motherboard",
        value: "ASUS ROG STRIX Z790-E GAMING WIFI (BIOS 2301)",
      },
      { label: "Graphics card", value: "NVIDIA GeForce RTX 4070 Ti" },
      { label: "Memory", value: "32 GB" },
      { label: "Windows", value: "Windows 11 24H2 (build 26100)" },
      { label: "NZXT device", value: "NZXT Kraken Elite" },
      { label: "Discord", value: "Running" },
    ],
    features: [
      {
        id: "sensors",
        name: "Temperatures and motherboard fans",
        available: true,
        reason: null,
      },
      {
        id: "cooling",
        name: "NZXT cooler: pump, fans and screen",
        available: true,
        reason: null,
      },
      {
        id: "nvidia",
        name: "NVIDIA graphics: driver settings, displays and overclocking",
        available: true,
        reason: null,
      },
      {
        id: "lighting",
        name: "Lighting through OpenRGB",
        available: true,
        reason: null,
      },
      {
        id: "capture",
        name: "Recording and instant replay",
        available: true,
        reason: null,
      },
      { id: "presence", name: "Discord status", available: true, reason: null },
      {
        id: "cpu",
        name: "Processor: details and Windows power settings",
        available: true,
        reason: null,
      },
      {
        id: "bios",
        name: "Processor settings in the BIOS",
        available: false,
        reason: "Only for the ASUS board and BIOS version it was made for.",
      },
      {
        id: "gcc",
        name: "Taking the lights over from GIGABYTE Control Center",
        available: false,
        reason: "GIGABYTE Control Center is not installed.",
      },
      {
        id: "richpresence",
        name: "Copying settings from RichPresence",
        available: false,
        reason: "RichPresence is not installed.",
      },
    ],
    helpers: {
      items: [
        {
          id: "openrgb",
          name: "OpenRGB",
          what: "Sets the colours of your RGB lights. RigControl keeps its own copy in its Program Files folder.",
          licence: "GPL-2.0-only (its Qt files: LGPL-3.0)",
          carried: true,
          installed: helpersInstalled,
        },
        {
          id: "pawnio",
          name: "PawnIO",
          what: "A signed Windows driver that RigControl needs to read temperatures and control fans.",
          licence:
            "GPL-2.0 or later, with PawnIO's own exception (see pawnio.eu)",
          carried: true,
          installed: true,
        },
        {
          id: "equalizerapo",
          name: "Equalizer APO",
          what: "Puts RigControl's audio equaliser on your sound output. Windows needs one restart after it is installed.",
          licence: "GPL-2.0",
          carried: true,
          installed: helpersInstalled,
        },
      ],
      consented: helpersInstalled,
      needsYes: !helpersInstalled,
      pending: !helpersInstalled,
      serviceWillMove: !helpersInstalled,
      notCarried: [],
      problems: [],
    },
    findings: healthFindings,
  });

  const ok = <T>(v: T) =>
    new Promise<T>((r) => window.setTimeout(() => r(structuredClone(v)), 120));

  // Phone link (made-up; the preview never connects to a relay).
  let link = {
    enabled: true,
    relaySet: true,
    relay: "relay.example.workers.dev",
    connection: "online" as "off" | "connecting" | "online" | "waiting",
    message: "Connected to the relay.",
    pairing: null as null | { code: string; groups: string[]; qrSvg: string; qrText: string; expiresAt: string },
    pairingError: null as string | null,
    keysUnreadable: false,
    phones: [
      {
        id: "s-cAp3rrut4EfrWaw6fc5Ykr_lc0qYFZmXVsTT2CQ8k",
        name: "iPhone",
        added: new Date(Date.now() - 86400000 * 3).toISOString(),
        lastSeen: new Date(Date.now() - 600000).toISOString(),
        online: false,
      },
    ],
  };
  const mockQr = () => {
    // Not a real QR code: a fixed pattern of squares, enough to show where the code goes.
    let cells = "";
    for (let y = 0; y < 25; y++)
      for (let x = 0; x < 25; x++)
        if (((x * 7 + y * 13) % 5 === 0) || (x < 7 && y < 7) || (x > 17 && y < 7) || (x < 7 && y > 17))
          cells += `<rect x="${x}" y="${y}" width="1" height="1"/>`;
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="-2 -2 29 29"><rect x="-2" y="-2" width="29" height="29" fill="#fff"/><g fill="#000">${cells}</g></svg>`;
  };

  // Updates, GitHub and dev mode (made-up; nothing is ever sent anywhere).
  let emitLater: (event: string, data: unknown) => void = () => {};
  let updates = {
    current: "1.1.2",
    autoCheck: true,
    lastCheck: new Date().toISOString(),
    checking: false,
    latest: "1.1.3",
    note: null as string | null,
    error: null as string | null,
    channel: "public" as "public" | "test",
    testChannelAllowed: false,
    switchBackPending: false,
    available: {
      version: "1.1.3",
      size: 214958080,
      published: new Date().toISOString(),
      releaseUrl: "https://github.com/noice912/RigControl/releases",
      notes: "Fixes and small improvements.",
      downgrade: false,
      preRelease: false,
    } as null | {
      version: string;
      size: number;
      published: string;
      releaseUrl: string;
      notes: string | null;
      downgrade: boolean;
      preRelease: boolean;
    },
    canInstall: true,
    elevated: true,
    installing: null as string | null,
    progress: null as number | null,
  };
  let github = {
    configured: true,
    notSetUp: null as string | null,
    login: null as string | null,
    maintainer: false,
    signingIn: false,
    userCode: null as string | null,
    verificationUri: null as string | null,
    expiresAt: null as string | null,
    problem: null as string | null,
  };
  let dev = {
    supported: true,
    notSupported: null as string | null,
    registered: false,
    request: null as string | null,
    pcName: "MY-PC",
    keyProblem: null as string | null,
    hasToken: false,
    tokenProblem: null as string | null,
    enrolled: false,
    subject: null as string | null,
    unlocked: false,
    locksAt: null as string | null,
    defaultKeyPath: "C:\\Users\\you\\.rigcontrol-keys\\update-signing.pem",
  };
  const notThere = (method: string) => new RpcError("unknownMethod", `Unknown method '${method}'.`);

  return {
    subscribe(emit: (event: string, data: unknown) => void) {
      emitLater = emit;
      window.setInterval(() => {
        liquid = Math.round((liquid + (Math.random() - 0.5) * 0.2) * 10) / 10;
        emit("sensors.snapshot", snapshot());
        emit("cooling.status", coolingStatus());
      }, 1000);
      window.setInterval(() => {
        if (listenStatus.state !== "running") return;
        const g = listenStatus.settings.gainPercent / 100;
        listenStatus = { ...listenStatus, level: Math.min(0.98, Math.random() * 0.08 * g) };
        emit("listen.status", listenStatus);
      }, 100);
    },

    async call(method: string, params: any): Promise<unknown> {
      switch (method) {
        case "app.getInfo":
          return ok({
            version: "1.0.0",
            isElevated: false,
            dataDirectory: "C:\\Users\\you\\AppData\\Local\\RigControl",
            logDirectory: "…\\logs",
            machineName: "MY-PC",
          });
        case "app.getModules":
          return ok(modules);
        case "app.getSettings":
          return ok({ ...settings });
        case "app.setSettings":
          settings = { ...settings, ...params };
          return ok({ ...settings });
        case "app.restartAsAdmin":
          throw new RpcError(
            "cancelled",
            "Administrator permission was not granted.",
          );
        case "app.openExternal":
          window.open(params.url, "_blank", "noopener");
          return ok({ opened: true });
        case "app.openLogFolder":
          return ok({ opened: true });
        case "app.getLogs":
          return ok([
            {
              time: new Date().toISOString(),
              level: "info",
              source: "app",
              message: "RigControl 1.0.0 starting. Elevated=False.",
            },
            {
              time: new Date().toISOString(),
              level: "warn",
              source: "cooling",
              message: "NZXT CAM is running; cooling stays read-only.",
            },
          ]);
        case "app.setNativeView":
          return ok({ view: params?.view ?? null });
        case "app.getAudioStatus":
          return ok({ state: "running", message: null });
        case "app.pickFile":
          return ok({ path: "C:\\Games\\Example\\Game.exe" });

        case "sensors.getSnapshot":
          return ok(snapshot());
        case "sensors.getArmouryCrate":
          return ok({
            installed: true,
            running: ["Armoury Crate helper", "ASUS framework"],
            startsWithWindows: true,
          });
        case "sensors.closeArmouryCrate":
          healthFindings = healthFindings.filter(
            (f) => f.id !== "sensors.armoury-crate",
          );
          return ok({
            installed: true,
            running: [],
            startsWithWindows: !params?.disableAutoStart,
          });
        case "sensors.setArmouryCrateAutoStart":
          return ok({
            installed: true,
            running: [],
            startsWithWindows: !!params?.enabled,
          });
        case "sensors.getGpuFans":
          return ok([
            {
              id: "/gpu-nvidia/0/control/1",
              name: "Graphics card fans",
              rpmSensorId: null,
              mode: "auto",
              dutyPercent: 0,
              curve: null,
              minDutyPercent: 30,
              canControl: true,
              reason: null,
            },
          ]);
        case "sensors.getFanControls":
          throw new RpcError(
            "needsAdmin",
            "Run RigControl as administrator to control motherboard fans.",
          );
        case "sensors.getTemperatureSources":
          return ok(
            snapshot().temperatures.map(({ id, name, hardware }) => ({
              id,
              name,
              hardware,
            })),
          );
        case "sensors.setFanFixed":
        case "sensors.setFanCurve":
        case "sensors.setFanAuto":
          return ok(fanControls[0]);

        case "cooling.getDevices":
        case "cooling.rescan":
          return ok(coolingStatus());
        case "cooling.setCamAutoStart":
          camAutoStart = !!params?.enabled;
          return ok(coolingStatus());
        case "cooling.closeCam":
          if (params?.disableAutoStart) camAutoStart = false;
          blockedBy.length = 0;
          modules[2] = { ...modules[2]!, state: "ready", message: null };
          return ok(coolingStatus());
        case "cooling.setCurve": {
          if (blockedBy.length)
            throw new RpcError("unavailable", "NZXT CAM is running.");
          const ch = kraken.channels.find((c) => c.id === params.channel)!;
          ch.mode = "curve";
          ch.curve = params.points;
          ch.dutyPercent = evaluateCurve(params.points, liquid);
          return ok(coolingStatus().devices[0]);
        }
        case "cooling.setFixed": {
          if (blockedBy.length)
            throw new RpcError("unavailable", "NZXT CAM is running.");
          const dev = [kraken, controller].find(
            (d) => d.id === params.deviceId,
          )!;
          const ch = dev.channels.find((c) => c.id === params.channel)!;
          if (params.dutyPercent < ch.minDutyPercent)
            throw new RpcError(
              "unsafe",
              `${ch.name} must stay at ${ch.minDutyPercent}% or more.`,
            );
          ch.mode = "fixed";
          ch.fixedDutyPercent = params.dutyPercent;
          ch.dutyPercent = params.dutyPercent;
          return ok(coolingStatus().devices.find((d) => d.id === dev.id));
        }
        case "cooling.setLcdScreen": {
          if (blockedBy.length)
            throw new RpcError("unavailable", "NZXT CAM is running.");
          const s = kraken.screen!;
          kraken.screen = {
            ...s,
            mode: params.mode ?? s.mode,
            layout: params.layout ?? s.layout,
            primary: params.primary ?? s.primary,
            secondary: params.secondary ?? s.secondary,
            accent: params.accent ?? s.accent,
            mediaName: params.path
              ? String(params.path).split("\\").pop()!
              : s.mediaName,
            tertiary: params.tertiary ?? s.tertiary,
            backgroundName:
              params.background === undefined
                ? s.backgroundName
                : params.background
                  ? String(params.background).split("\\").pop()!
                  : null,
            url: params.url ?? s.url,
            live: ["infographic", "clock", "visualizer", "web"].includes(
              params.mode ?? s.mode,
            ),
          };
          return ok(coolingStatus().devices[0]);
        }
        case "cooling.getLcdPreview": {
          const accent = params?.accent ?? kraken.screen!.accent;
          const two = (params?.layout ?? kraken.screen!.layout) === "dual";
          const text = two ? "62 | 48" : "62";
          const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 640 640"><rect width="640" height="640" fill="#000"/><circle cx="320" cy="320" r="270" fill="none" stroke="${accent}" stroke-width="30"/><text x="320" y="370" font-family="Segoe UI" font-size="${two ? 110 : 190}" font-weight="700" fill="#fff" text-anchor="middle">${text}</text></svg>`;
          return ok({
            image: "data:image/svg+xml;utf8," + encodeURIComponent(svg),
          });
        }
        case "cooling.setLcd":
          kraken.lcd = {
            ...kraken.lcd!,
            ...("brightness" in params
              ? { brightness: params.brightness }
              : {}),
            ...("orientation" in params
              ? { orientation: params.orientation }
              : {}),
          };
          return ok(coolingStatus().devices[0]);

        case "nvidia.getInfo":
          return ok({
            available: true,
            driverVersion: "621.24",
            driverBranch: "r620_00",
            gpus: [
              {
                index: 0,
                name: "NVIDIA GeForce RTX 4070 Ti",
                vramMB: 12282,
                busId: "1:0",
                chip: "AD104",
                family: "GeForce RTX 40 series",
                architecture: "Ada Lovelace",
              },
            ],
            limitations: [
              "Recording, instant replay and the in-game overlay (ShadowPlay)",
              "Per-game optimal settings and DLSS overrides",
              "RTX Video and RTX HDR for browser video",
            ],
          });
        case "nvidia.getPower":
          return ok(power);
        case "nvidia.setPowerLimit":
          power = { ...power, limitW: params.watts };
          return ok(power);
        case "lighting.getLayout":
        case "lighting.setLayout":
          return ok({
            perLed: true,
            zones: [
              {
                key: "kb",
                device: "Razer Blackwidow V4 75%",
                zone: 0,
                name: "Keyboard",
                leds: 12,
                matrixWidth: 6,
                matrixHeight: 2,
                matrix: [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
                connected: true,
                placed: {
                  key: "kb",
                  zone: 0,
                  x: 0.3,
                  y: 0.6,
                  w: 0.4,
                  h: 0.25,
                  reverse: false,
                },
              },
              {
                key: "fan",
                device: "NZXT RGB & Fan Controller",
                zone: 1,
                name: "Hue 2 Channel 2",
                leds: 20,
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: {
                  key: "fan",
                  zone: 1,
                  x: 0.05,
                  y: 0.05,
                  w: 0.9,
                  h: 0.06,
                  reverse: false,
                },
              },
              {
                key: "nanoleaf|Lines|S1",
                device: "Lines (Nanoleaf)",
                zone: -1,
                name: "Whole device",
                leds: 6,
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: {
                  key: "nanoleaf|Lines|S1",
                  zone: -1,
                  x: 0.62,
                  y: 0.15,
                  w: 0.3,
                  h: 0.4,
                  reverse: false,
                },
                segments: [
                  [0, 1, 0.25, 0.55],
                  [0.25, 0.55, 0.5, 1],
                  [0.5, 1, 0.75, 0.55],
                  [0.75, 0.55, 1, 1],
                  [0.25, 0.55, 0.5, 0.1],
                  [0.5, 0.1, 0.75, 0.55],
                ],
              },
              ...netLights.paired.map((l) => ({
                key: l.id,
                device: `${l.name} (${l.brandName})`,
                zone: -1,
                name: "Whole device",
                leds: Math.max(1, l.points),
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: null,
              })),
              {
                key: "gpu",
                device: "Gigabyte GeForce RTX 4070 Ti Eagle OC",
                zone: -1,
                name: "Whole device",
                leds: 5,
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: null,
              },
              {
                key: "gpu",
                device: "Gigabyte GeForce RTX 4070 Ti Eagle OC",
                zone: 0,
                name: "GPU zone 1",
                leds: 1,
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: null,
              },
              {
                key: "gpu",
                device: "Gigabyte GeForce RTX 4070 Ti Eagle OC",
                zone: 1,
                name: "GPU zone 2",
                leds: 1,
                matrixWidth: 0,
                matrixHeight: 0,
                matrix: null,
                connected: true,
                placed: null,
              },
            ],
          });
        case "lighting.getSyncPreview": {
          let px = "";
          for (let y = 0; y < 27; y++)
            for (let x = 0; x < 48; x++)
              px +=
                x < 24
                  ? y < 13
                    ? "E0402A"
                    : "2A6FE0"
                  : y < 13
                    ? "30C070"
                    : "F0B44C";
          return ok({ width: 48, height: 27, pixels: px });
        }
        case "printer.getStatus":
          return ok(printerStatus);
        case "printer.pair": {
          const address = String(params?.address ?? "");
          if (!/^(10|192\.168|172\.(1[6-9]|2\d|3[01])|169\.254)\.\d{1,3}(\.\d{1,3}){1,2}$/.test(address))
            throw new RpcError(
              "invalidArgs",
              "Type the printer's address the way its screen shows it, like 192.168.1.100. Only addresses on your own network are accepted.",
            );
          if (!/^[A-Za-z0-9]{4,32}$/.test(String(params?.accessCode ?? "")))
            throw new RpcError("invalidArgs", "Type the access code from the printer's screen (Settings > LAN Only). It is made of letters and numbers.");
          printerStatus = {
            paired: true,
            name: "Bambu Lab H2C",
            address,
            connection: "online",
            message: null,
            firmware: "01.03.00.00",
            // Just finished, so the preview shows the controls that are refused during a print too.
            state: "FINISH",
            job: "Cable clip x4",
            percent: 100,
            minutesLeft: null,
            layer: 164,
            totalLayers: 164,
            jobs: [],
            chamberMinC: 40,
            chamberMaxC: 65,
            temps: [
              { name: "Right nozzle", nowC: 48, targetC: null },
              { name: "Left nozzle", nowC: 41, targetC: null },
              { name: "Bed", nowC: 44, targetC: null },
              { name: "Chamber", nowC: 38, targetC: null },
            ],
            lightOn: true,
            errorCode: null,
            wifiSignal: "-50dBm",
            ams: [
              {
                unit: 1,
                name: "AMS",
                feeds: "right",
                dryTargetC: null,
                canDry: false,
                dryMinC: null,
                dryMaxC: null,
                humidityPercent: 33,
                tempC: 23.9,
                dryMinutesLeft: null,
                slots: [
                  { slot: 1, type: null, filamentId: null, material: null, color: null, remainPercent: null },
                  { slot: 2, type: "PETG-CF", filamentId: "GFG50", material: "PETG-CF", color: "#16B08E", remainPercent: 20 },
                  { slot: 3, type: null, filamentId: null, material: null, color: null, remainPercent: null },
                  { slot: 4, type: null, filamentId: null, material: null, color: null, remainPercent: null },
                ],
              },
              {
                unit: 2,
                name: "AMS 2 Pro",
                feeds: "left",
                dryTargetC: 45,
                canDry: true,
                dryMinC: 45,
                dryMaxC: 65,
                humidityPercent: 18,
                tempC: 44.7,
                dryMinutesLeft: 1120,
                slots: [
                  { slot: 1, type: "PLA", filamentId: "GFA00", material: "PLA Silk+", color: "#D02727", remainPercent: 100 },
                  { slot: 2, type: "PLA", filamentId: "GFA00", material: "PLA Basic", color: "#FEC600", remainPercent: 90 },
                  { slot: 3, type: null, filamentId: null, material: null, color: null, remainPercent: null },
                  { slot: 4, type: "PLA", filamentId: "GFA00", material: "PLA Silk", color: "#0047BB", remainPercent: 45 },
                ],
              },
            ],
            updatedAt: new Date().toISOString(),
            nozzles: [
              { id: 0, name: "Right nozzle", maxC: 350 },
              { id: 1, name: "Left nozzle", maxC: 300 },
            ],
            bedMaxC: 120,
            fans: [
              { id: 1, name: "Part cooling fan", percent: 0, mode: "set" },
              { id: 2, name: "Auxiliary fan", percent: 0, mode: "set" },
              { id: 3, name: "Exhaust fan", percent: 30, mode: "set" },
              { id: 6, name: "Heating fan", percent: 0, mode: "off" },
            ],
            air: { mode: "cooling", modes: ["cooling", "heating"], filter: false },
            calibrations: ["bedLevelling", "vibration", "motorNoise", "nozzleOffset", "highTempBed"],
            stage: null,
            camera: true,
          };
          emitLater("printer.status", printerStatus);
          return ok(printerStatus);
        }
        case "printer.getCameraFrame":
          if (printerStatus.connection !== "online") return ok({ available: false, jpeg: null, at: null, problem: "The printer isn't connected right now." });
          return ok({ available: true, jpeg: printerMockPicture(), at: new Date().toISOString(), problem: null });
        case "printer.startCalibration": {
          if (printerStatus.connection !== "online") throw new RpcError("unavailable", "The printer isn't connected right now.");
          if (["RUNNING", "PAUSE", "PREPARE"].includes(printerStatus.state ?? "")) throw new RpcError("unsafe", "A calibration is not started while a print is running.");
          const steps: string[] = params?.steps ?? [];
          if (steps.length === 0) throw new RpcError("invalidArgs", "Choose at least one calibration step.");
          const words: Record<string, string> = {
            bedLevelling: "Levelling the bed",
            vibration: "Vibration compensation",
            motorNoise: "Motor noise cancellation",
            nozzleOffset: "Nozzle offset calibration",
            highTempBed: "High-temperature bed levelling",
          };
          printerStatus = { ...printerStatus, state: "RUNNING", job: "Calibration", percent: 0, layer: null, totalLayers: null, stage: words[steps[0] ?? ""] ?? null };
          emitLater("printer.status", printerStatus);
          return ok(printerStatus);
        }
        case "printer.forget":
          printerStatus = printerNotPaired;
          emitLater("printer.status", printerStatus);
          return ok(printerStatus);
        case "printer.setLight":
        case "printer.pause":
        case "printer.resume":
        case "printer.stop":
        case "printer.setChamberTarget":
        case "printer.startDrying":
        case "printer.stopDrying":
        case "printer.home":
        case "printer.setNozzleTarget":
        case "printer.setBedTarget":
        case "printer.setFan":
        case "printer.setAirMode":
        case "printer.setAirFilter":
          printerAct(method.slice("printer.".length), params);
          return ok(printerStatus);
        case "printer.inspectJob":
          return ok(printerMockJob);
        case "printer.getSlicer":
          return ok({
            available: true,
            name: "Bambu Studio",
            problem: null,
            buildPlates: ["Textured PEI Plate", "High Temp Plate", "Engineering Plate", "Supertack Plate", "Cool Plate"],
            buildPlate: null,
          });
        case "printer.sliceModel": {
          // The preview's file picker hands back a made-up path; whatever it is, it "slices" into a small boat.
          const unit = printerStatus.ams.find((a) => a.unit === params?.unit);
          const slot = unit?.slots.find((s) => s.slot === params?.slot);
          if (!unit || !slot?.type) throw new RpcError("invalidArgs", "Choose the slot whose filament the model should be printed with.");
          if (!params?.buildPlate) throw new RpcError("invalidArgs", "Choose the build plate that is on the printer.");
          await new Promise((r) => setTimeout(r, 900));
          return ok({
            path: "C:\\Users\\you\\AppData\\Local\\RigControl\\printer\\slices\\preview\\Benchy.gcode.3mf",
            job: {
              name: "Benchy.gcode.3mf",
              sizeMB: 3.3,
              plates: [{ plate: 1, minutes: 41, filaments: [{ id: 1, type: slot.type, color: slot.color, grams: 11.8, nozzle: unit.feeds }] }],
              onPrinter: false,
            },
            printer: "Bambu Lab H2C 0.4 nozzle",
            process: "0.20mm Standard @BBL H2C",
            filament: `Bambu ${slot.material ?? slot.type} @BBL H2C`,
            unit: unit.unit,
            slot: slot.slot,
            buildPlate: String(params.buildPlate),
          });
        }
        case "printer.sendJob": {
          if (!printerStatus.paired) throw new RpcError("unavailable", "Connect a printer first.");
          for (const percent of [0, 25, 50, 75]) {
            emitLater("printer.upload", { name: printerMockJob.name, percent, done: false });
            await new Promise((r) => setTimeout(r, 250));
          }
          // A file that was sliced in the preview keeps what the "slice" said about it.
          const slicedHere = String(params?.path ?? "").includes("\\slices\\");
          const sent = slicedHere
            ? { name: "Benchy.gcode.3mf", sizeMB: 3.3, plates: [{ plate: 1, minutes: 41, filaments: [{ id: 1, type: "PLA", color: "#FEC600", grams: 11.8, nozzle: "left" }] }], onPrinter: true }
            : { ...printerMockJob, onPrinter: true };
          printerStatus = { ...printerStatus, jobs: [sent] };
          emitLater("printer.upload", { name: sent.name, percent: 100, done: true });
          return ok(sent);
        }
        case "printer.removeJob":
          printerStatus = { ...printerStatus, jobs: printerStatus.jobs.filter((j) => j.name !== params?.name) };
          return ok(printerStatus);
        case "printer.startJob":
          if (!printerStatus.jobs.some((j) => j.name === params?.name))
            throw new RpcError("invalidArgs", "RigControl only starts or removes a file it sent itself since it was started. Send the file first.");
          printerStatus = { ...printerStatus, state: "PREPARE", job: String(params?.name), percent: 0, layer: 0, minutesLeft: 91 };
          return ok(printerStatus);
        case "printer.runQueue": {
          const steps: { method: string; args?: unknown }[] = params?.steps ?? [];
          let failed = false;
          const results = steps.map((s) => {
            if (failed) return { method: s.method, outcome: "notRun", message: null };
            try {
              printerAct(s.method, s.args);
              return { method: s.method, outcome: "done", message: null };
            } catch (err) {
              failed = true;
              return { method: s.method, outcome: "failed", message: err instanceof Error ? err.message : String(err) };
            }
          });
          return ok({ steps: results, status: printerStatus });
        }
        case "health.getReport":
          return ok(healthReport());
        case "health.rescan":
          healthScannedAt = new Date().toISOString();
          return ok(healthReport());
        case "app.getFirstRun":
          return ok(firstRun());
        case "app.installHelpers": {
          const equaliser = !helpersInstalled;
          helpersInstalled = true;
          return ok({
            ...firstRun(),
            restartSuggested: equaliser,
            restartForEqualiser: equaliser,
          });
        }
        case "app.quit":
          return ok({ quitting: true }); // the preview stays open
        case "app.completeFirstRun":
          firstRunAutostart = !!params?.autostart;
          firstRunDone = true;
          try {
            window.localStorage.setItem("rigcontrol.mock.firstRunDone", "1");
          } catch {
            // storage unavailable
          }
          return ok({
            ...firstRun(),
            restartSuggested: firstRunAutostart,
            restartForAutostart: firstRunAutostart,
          });
        case "app.restartPc":
          return ok({ scheduled: true, seconds: 30 }); // the preview never restarts anything
        case "app.cancelRestartPc":
          return ok({ cancelled: true });
        case "app.getBundled":
          return ok({
            status: {
              openRgbCarried: true,
              openRgbPath: helpersInstalled
                ? "C:\\Program Files\\RigControl\\OpenRGB\\OpenRGB.exe"
                : null,
              openRgbServiceUsesIt: helpersInstalled,
              pawnIoCarried: true,
              pawnIoInstalled: true,
              equalizerApoCarried: true,
              equalizerApoInstalled: helpersInstalled,
              notes: [],
            },
            helpers: firstRun().helpers,
            oldApps: [
              {
                id: "gcc",
                name: "GIGABYTE Control Center",
                version: "26.10.21.01",
                why: "RigControl runs the graphics card's lights and fans.",
              },
            ],
            elevated: true,
          });
        case "app.uninstallOldApp":
          return ok({ started: "GIGABYTE Control Center" });
        case "app.getLicences":
          return ok([
            {
              name: "TERMS-OF-USE.md",
              text: "# RigControl terms of use\n\nBy installing RigControl you agree to these terms. (Preview text.)",
            },
            {
              name: "LICENSE",
              text: "GNU GENERAL PUBLIC LICENSE\nVersion 3, 29 June 2007\n\n(Preview text.)",
            },
            {
              name: "THIRD-PARTY-NOTICES.md",
              text: "# Third-party notices\n\n(Preview text.)",
            },
            { name: "LICENSES/MIT.txt", text: "MIT License\n\n(Preview text.)" },
          ]);
        case "lighting.getGcc":
          return ok({
            installed: true,
            running: true,
            startsWithWindows: true,
            disabledByRigControl: false,
          });
        case "lighting.takeOverGcc":
        case "lighting.giveBackGcc":
          return ok({
            gcc: {
              installed: true,
              running: false,
              startsWithWindows: false,
              disabledByRigControl: method === "lighting.takeOverGcc",
            },
            status: null,
          });
        case "lighting.getNetworkLights":
        case "lighting.cancelNetworkScan":
          return ok(netLights);
        case "lighting.scanNetworkLights": {
          if (
            params?.brand &&
            !netLights.brands.some((b) => b.brand === params.brand)
          )
            throw new RpcError(
              "invalidArgs",
              "RigControl doesn't know that brand of light.",
            );
          const all: NetworkLights["found"] = [
            {
              brand: "nanoleaf",
              brandName: "Nanoleaf",
              deviceId: "at 192.0.2.61",
              name: "Nanoleaf at 192.0.2.61",
              model: "",
              address: "192.0.2.61",
              paired: false,
            },
            {
              brand: "wled",
              brandName: "WLED",
              deviceId: "a1b2c3d4e5f6",
              name: "Desk strip",
              model: "WLED 0.15.0 (esp32)",
              address: "192.0.2.70",
              paired: false,
            },
            {
              brand: "hue",
              brandName: "Philips Hue",
              deviceId: "001788fffe123456",
              name: "Hue Bridge",
              model: "BSB002",
              address: "192.0.2.80",
              paired: false,
            },
          ];
          const kept = params?.brand
            ? netLights.found.filter((f) => f.brand !== params.brand)
            : [];
          netLights = {
            ...netLights,
            found: [
              ...kept,
              ...all.filter((f) => !params?.brand || f.brand === params.brand),
            ].map((f) => ({
              ...f,
              paired: netLights.paired.some(
                (l) => l.brand === f.brand && l.deviceId === f.deviceId,
              ),
            })),
            scanProblems: params?.brand
              ? []
              : [
                  "Govee: Windows didn't let RigControl listen for answers. Allow RigControl on private networks, then search again.",
                ],
            scanStopped: false,
            scanFinished: netLights.brands
              .filter((b) => !params?.brand || b.brand === params.brand)
              .map((b) => b.brand),
          };
          return later(netLights, 2500);
        }
        case "lighting.pairNetworkLight": {
          const b = netLights.brands.find((x) => x.brand === params?.brand);
          if (!b)
            throw new RpcError(
              "invalidArgs",
              "RigControl doesn't know that brand of light.",
            );
          if (!/^192\.0\.2\.\d{1,3}$/.test(params.address ?? ""))
            throw new RpcError(
              "invalidArgs",
              "That address isn't on your home network. Type the light's own address, for example the one your router shows for it.",
            );
          // Cololight can't be searched for: a typed address pairs in the sample data.
          const f =
            netLights.found.find(
              (x) => x.brand === b.brand && x.address === params.address,
            ) ??
            (b.brand === "cololight"
              ? {
                  brand: b.brand,
                  brandName: b.name,
                  deviceId: "0a1b2c3d4e5f",
                  name: "Cololight Hexagon",
                  model: "Hexagon",
                  address: params.address as string,
                  paired: false,
                }
              : undefined);
          if (!f) {
            await later(null, 1500);
            throw new RpcError(
              "unavailable",
              `It doesn't answer at ${params.address}. Check the light is switched on and on the same network as this PC.`,
            );
          }
          const strip = b.brand === "wled";
          netLights = {
            ...netLights,
            paired: [
              ...netLights.paired.filter(
                (l) => !(l.brand === b.brand && l.deviceId === f.deviceId),
              ),
              {
                id:
                  b.brand === "nanoleaf"
                    ? `nanoleaf|${f.name}|${f.deviceId}`
                    : `net|${b.brand}|${f.deviceId}`,
                brand: b.brand,
                brandName: b.name,
                deviceId: f.deviceId,
                name: f.name,
                model: f.model,
                address: f.address,
                tested: b.tested,
                kind: strip
                  ? "strip"
                  : b.brand === "nanoleaf"
                    ? "points"
                    : "single",
                points: strip ? 60 : b.brand === "nanoleaf" ? 9 : 1,
                pointName: strip
                  ? "LED"
                  : b.brand === "nanoleaf"
                    ? "panel"
                    : b.brand === "govee"
                      ? "piece"
                      : "light",
                placed: false,
                streaming: false,
                problem: null,
                note:
                  b.brand === "hue"
                    ? "4 lights on this bridge follow together as one colour each."
                    : null,
                controls: netControls(b.brand),
                on: b.brand === "govee" ? null : true,
                brightness: b.brand === "govee" ? null : 80,
                color: null,
                takenOver: false,
                joinsEverything: b.brand !== "hue",
                followsUnplaced: b.brand !== "hue",
              },
            ],
            found: netLights.found.map((x) =>
              x === f ? { ...x, paired: true } : x,
            ),
          };
          return later(netLights, b.returnsSecret ? 3000 : 600);
        }
        case "lighting.setNetworkLight": {
          const l = netLights.paired.find((x) => x.id === params?.id);
          if (!l) throw new RpcError("invalidArgs", "That light isn't paired.");
          if (
            params.on == null &&
            params.brightness == null &&
            params.color == null
          )
            throw new RpcError(
              "invalidArgs",
              "Say what to change: on, brightness or colour.",
            );
          if (
            params.brightness != null &&
            (params.brightness < 0 || params.brightness > 100)
          )
            throw new RpcError("invalidArgs", "Brightness is 0 to 100%.");
          if (params.color != null && !/^#[0-9a-f]{6}$/i.test(params.color))
            throw new RpcError("invalidArgs", "Colours are #RRGGBB.");
          const c = l.controls ?? netControls(l.brand);
          if (
            params.color != null &&
            params.color !== "#000000" &&
            !c.colour.can
          )
            throw new RpcError("unavailable", c.colour.why ?? "No colour.");
          netLights = {
            ...netLights,
            paired: netLights.paired.map((x) =>
              x.id === l.id ? changeNetLight(x, params) : x,
            ),
          };
          return later(netLights, 400);
        }
        case "lighting.giveBackNetworkLight": {
          const l = netLights.paired.find((x) => x.id === params?.id);
          if (!l) throw new RpcError("invalidArgs", "That light isn't paired.");
          if (!l.takenOver)
            throw new RpcError(
              "invalidArgs",
              "RigControl hasn't changed this light, so there is nothing to give back.",
            );
          netLights = {
            ...netLights,
            paired: netLights.paired.map((x) =>
              x.id === l.id
                ? {
                    ...x,
                    takenOver: false,
                    on: true,
                    brightness: 60,
                    color: null,
                  }
                : x,
            ),
          };
          return later(netLights, 400);
        }
        case "lighting.forgetNetworkLight":
          if (!netLights.paired.some((l) => l.id === params?.id))
            throw new RpcError("invalidArgs", "That light isn't paired.");
          netLights = {
            ...netLights,
            paired: netLights.paired.filter((l) => l.id !== params.id),
            found: netLights.found.map((f) =>
              `net|${f.brand}|${f.deviceId}` === params.id
                ? { ...f, paired: false }
                : f,
            ),
          };
          return ok(netLights);
        case "lighting.getSync":
        case "lighting.setSync":
        case "lighting.listSyncSources":
          return ok({
            enabled: true,
            source: "",
            sourceName: null,
            brightness: 100,
            status: "Following the screen",
            color: "#3A7BFF",
            sources: [{ id: "usb1", name: "USB Video", present: true }],
            captureSize: null,
            vivid: true,
            bass: true,
            bassStrength: 70,
            bassProblem: null,
            treble: true,
            trebleStrength: 50,
            audioGain: 100,
            mid: true,
            midStrength: 50,
            effect: "wave",
            effects: [
              {
                id: "screen",
                name: "Screen ambience",
                description:
                  "Every light takes the colours of your screen or a capture card.",
                group: "Screen",
                audio: false,
                uses: [],
              },
              {
                id: "solid",
                name: "Solid colour",
                description: "One steady colour everywhere.",
                group: "Simple",
                audio: false,
                uses: ["color1"],
              },
              {
                id: "breathing",
                name: "Breathing",
                description: "A colour that slowly fades in and out.",
                group: "Simple",
                audio: false,
                uses: ["color1", "speed"],
              },
              {
                id: "cycle",
                name: "Colour cycle",
                description:
                  "Every light moves through the whole colour wheel together.",
                group: "Simple",
                audio: false,
                uses: ["speed"],
              },
              {
                id: "wave",
                name: "Rainbow wave",
                description: "A rainbow that rolls across your setup.",
                group: "Animated",
                audio: false,
                uses: ["speed", "size", "direction"],
              },
              {
                id: "spiral",
                name: "Rainbow spiral",
                description: "A rainbow turning round the middle.",
                group: "Animated",
                audio: false,
                uses: ["speed", "size"],
              },
              {
                id: "gradient",
                name: "Gradient sweep",
                description: "Two colours flowing into each other.",
                group: "Animated",
                audio: false,
                uses: ["color1", "color2", "speed", "size", "direction"],
              },
              {
                id: "stars",
                name: "Starfield",
                description: "Stars twinkling on a background colour.",
                group: "Animated",
                audio: false,
                uses: ["color1", "color2", "speed", "size"],
              },
              {
                id: "rain",
                name: "Colour rain",
                description: "Drops of colour falling down.",
                group: "Animated",
                audio: false,
                uses: ["color1", "color2", "speed", "size"],
              },
              {
                id: "visualizer",
                name: "Audio visualiser",
                description:
                  "Bars that jump with the bass, mids and treble of what the PC plays.",
                group: "Audio",
                audio: true,
                uses: ["color1", "color2"],
              },
              {
                id: "ripple",
                name: "Bass ripple",
                description:
                  "Every bass hit sends a ring of colour out from the middle.",
                group: "Audio",
                audio: true,
                uses: ["color1", "speed", "size"],
              },
              {
                id: "audiocolor",
                name: "Sound colour",
                description:
                  "The colour follows the music: bass is red, mids green, treble blue.",
                group: "Audio",
                audio: true,
                uses: [],
              },
            ],
            effectParams: Object.fromEntries(
              [
                "screen",
                "solid",
                "breathing",
                "cycle",
                "wave",
                "spiral",
                "gradient",
                "stars",
                "rain",
                "visualizer",
                "ripple",
                "audiocolor",
              ].map((id) => [
                id,
                {
                  speed: 50,
                  color1: "#FF0040",
                  color2: "#0040FF",
                  direction: "right",
                  size: 50,
                },
              ]),
            ),
          });
        case "presence.getStatus":
        case "presence.setSettings":
        case "presence.setGameEnabled":
        case "presence.rescan":
        case "presence.disconnectSpotify":
          return ok({
            enabled: true,
            discordRunning: true,
            blocked:
              "RichPresence is running. Close it to let RigControl show your Discord status.",
            status: "Paused",
            playing: null,
            music: {
              player: "Spotify",
              title: "Song",
              artist: "Band",
              album: "",
              playing: true,
            },
            lyricLine: "a lyric line",
            app: null,
            scanning: false,
            scannedAt: new Date().toISOString(),
            games: [
              {
                id: "steam:223850",
                name: "3DMark",
                store: "Steam",
                matched: true,
                enabled: true,
                running: false,
                hasArt: false,
                canPlay: true,
              },
              {
                id: "folder:genshin",
                name: "Genshin Impact",
                store: "Folder",
                matched: true,
                enabled: true,
                running: true,
                hasArt: false,
                canPlay: true,
              },
            ],
            settings: {
              showMusic: true,
              showSpotify: true,
              showLyrics: true,
              showAlbumArt: true,
              showCurrentApp: false,
              showClaude: false,
              officialToDiscord: true,
              officialDelayMinutes: 2,
              genshinUid: "",
              extraFolders: [],
              showWatching: true,
              showWatchTitle: true,
              showWatchPoster: true,
              showWatchCasual: true,
              customMode: "separate",
              customStatuses: [
                {
                  id: "a1",
                  enabled: true,
                  type: 0,
                  name: "Building RigControl",
                  details: "C# and React",
                  state: "",
                  large_image: "",
                  large_text: "",
                  small_image: "",
                  small_text: "",
                  button1_label: "",
                  button1_url: "",
                  button2_label: "",
                  button2_url: "",
                  elapsed: true,
                  app_id: "",
                },
              ],
            },
            importedFromRichPresence: new Date().toISOString(),
            watching: "Netflix - Stranger Things",
            customShown: 1,
            customSkipped: null,
            customErrors: { a1: "Invalid asset" },
            extensionLinked: true,
            attachedUser: { id: "123456789012345678", name: "Alex" },
            discordState: "attached",
            discordReason: null,
            attachNote: null,
            extensionPort: 47610,
            setUp: true,
            setupNote: null,
            ownAppIds: [],
            spotifyConnected: true,
            musicSource: "pc",
            spotifyProblem: null,
          });
        case "overlay.getAudio":
        case "overlay.setVolume":
          return ok({
            master: 62,
            masterMuted: false,
            apps: [
              { pid: 1, name: "Spotify", volume: 80, muted: false },
              { pid: 2, name: "Discord", volume: 100, muted: false },
              { pid: 3, name: "Fortnite", volume: 55, muted: true },
            ],
          });
        case "overlay.getState":
        case "overlay.openDiscord":
        case "overlay.closeDiscord":
        case "overlay.forgetDiscord":
          return ok({
            enabled: true,
            hotkey: "Ctrl+Alt+G",
            hotkeyProblem: null,
            discordOpen: false,
            discordProblem: null,
            discordSignedIn: true,
            controller: true,
            gameBarButtonOff: true,
            pauseRemotePlay: true,
          });
        case "overlay.mediaKey":
        case "overlay.open":
        case "overlay.phone":
        case "overlay.hide":
          return ok(null);
        case "presence.getExtension":
          return ok({
            path: "C:\\Users\\you\\AppData\\Local\\RigControl\\browser-extension-1a2b3c4d",
          });
        case "presence.getArt":
          return ok(null);
        case "cpu.getInfo":
          return ok({
            name: "13th Gen Intel(R) Core(TM) i9-13900KF",
            vendor: "Intel",
            vendorId: "GenuineIntel",
            family: 6,
            model: 183,
            stepping: 1,
            cores: 24,
            threads: 32,
            performanceCores: 8,
            efficiencyCores: 16,
            known: true,
            generation: "13th gen Core",
            codeName: "Raptor Lake",
            line: "Desktop",
            summary: "13th gen Core (Raptor Lake), desktop",
            tested: true,
            note: null,
          });
        case "cpu.getPower":
          return ok(cpuPower);
        case "cpu.setPower": {
          const settings = cpuPower.settings.map((s) => {
            const ac = params?.ac?.[s.key];
            if (ac == null || ac === s.ac) return s;
            return {
              ...s,
              ac,
              originalAc: s.originalAc ?? s.ac,
              originalDc: s.originalDc ?? s.dc,
            };
          });
          const changed = settings.some((s) => s.originalAc != null);
          cpuPower = {
            ...cpuPower,
            settings,
            changed,
            changedPlans: changed ? ["Balanced"] : [],
          };
          return ok(cpuPower);
        }
        case "cpu.resetPower":
          cpuPower = cpuPowerStock();
          return ok(cpuPower);
        case "bios.getStatus":
          return ok({
            board: "ROG STRIX Z790-A GAMING WIFI II",
            biosVersion: "2301",
            elevated: true,
            supported: true,
            problem: null,
            variableName: "OcmrSettings",
            variableSize: 17546,
            variableAttributes: "non-volatile, boot, runtime (0x7)",
            backupPath: null,
            cpu: {
              profile: "intelExtreme",
              pl1: 0,
              pl2: 0,
              undervoltMv: 0,
              allCoreRatio: 0,
              notes: [],
            },
            cpuProblem: null,
            writable: null,
            writeProblem: null,
            restartNeeded: false,
            originalBackup: "x.bin",
            lastChanges: null,
            settings: [
              {
                name: "Ai Overclock Tuner",
                form: "Ai Tweaker",
                offset: 0,
                size: 1,
                kind: "oneof",
                value: 5,
                label: "XMP I",
                options: [
                  { value: 0, label: "Auto" },
                  { value: 5, label: "XMP I" },
                ],
                min: 0,
                max: 11,
                help: null,
                valueKnown: true,
              },
              {
                name: "Long Duration Package Power Limit",
                form: "Internal CPU Power Management",
                offset: 1358,
                size: 2,
                kind: "numeric",
                value: 253,
                label: null,
                options: null,
                min: 0,
                max: 4095,
                help: "Power limit 1, in watts.",
                valueKnown: true,
              },
            ],
          });
        case "nvidia.getOverclock":
          return ok(overclock);
        case "nvidia.setOverclock":
          overclock = {
            ...overclock,
            coreMHz: params.coreMHz ?? overclock.coreMHz,
            memoryMHz: params.memoryMHz ?? overclock.memoryMHz,
            applyAtStart: params.applyAtStart ?? overclock.applyAtStart,
          };
          return ok(overclock);
        case "nvidia.resetOverclock":
          overclock = { ...overclock, coreMHz: 0, memoryMHz: 0 };
          return ok(overclock);
        case "nvidia.getDriverSettings":
          return ok(driverSettings);
        case "nvidia.setDriverSetting": {
          const s = driverSettings.find((x) => x.key === params.key)!;
          s.value = params.value;
          s.isDefault = s.value === s.defaultValue;
          return ok(s);
        }
        case "nvidia.resetDriverSetting": {
          const s = driverSettings.find((x) => x.key === params.key)!;
          s.value = s.defaultValue ?? s.value;
          s.isDefault = true;
          return ok(s);
        }
        case "nvidia.listProfiles": {
          const all: DriverProfile[] = [
            {
              name: "Fortnite",
              programs: ["FortniteClient-Win64-Shipping.exe"],
              isPredefined: true,
              modifiedCount: 0,
            },
            {
              name: "Counter-Strike 2",
              programs: ["cs2.exe"],
              isPredefined: true,
              modifiedCount: 2,
            },
            {
              name: "Roblox",
              programs: ["RobloxPlayerBeta.exe"],
              isPredefined: true,
              modifiedCount: 0,
            },
          ];
          const q = String(params?.query ?? "").toLowerCase();
          return ok(
            all.filter(
              (p) =>
                p.name.toLowerCase().includes(q) ||
                p.programs.some((x) => x.toLowerCase().includes(q)),
            ),
          );
        }
        case "nvidia.addProgram":
          return ok({
            name: "Game",
            programs: ["Game.exe"],
            isPredefined: false,
            modifiedCount: 0,
          });
        case "nvidia.getDisplays":
          return ok(displays);
        case "nvidia.setDisplayMode":
          return ok({ applied: true, revertToken: "t1", revertInSeconds: 15 });
        case "nvidia.confirmDisplayMode":
          return ok({ kept: true });
        case "nvidia.revertDisplayMode":
          return ok({ reverted: true });
        case "nvidia.setVibrance":
          displays[0]!.vibrance!.value = params.value;
          return ok(displays[0]);
        case "drivers.getStatus":
        case "drivers.check": {
          const checked = method === "drivers.check" || driversChecked;
          driversChecked = checked;
          return ok({
            board: "ROG STRIX Z790-A GAMING WIFI II",
            checkedAt: checked ? new Date().toISOString() : null,
            checking: false,
            rows: checked
              ? [
                  {
                    key: "lan",
                    name: "Wired network (Intel I226)",
                    category: "LAN",
                    device: "Intel(R) Ethernet Controller I226-V",
                    installedVersion: "2.1.5.10",
                    availableVersion: "2.1.5.10",
                    availableTitle: "Intel I226 LAN driver",
                    released: "2026-03-31",
                    size: "5.22 MB",
                    fileId: "lan",
                    state: "current",
                    note: null,
                  },
                  {
                    key: "wifi",
                    name: "Wi-Fi",
                    category: "Wireless",
                    device: "Intel(R) Wi-Fi 7 BE202 160MHz",
                    installedVersion: "23.80.0.7",
                    availableVersion: "24.20.0.4",
                    availableTitle: "Intel Wi-Fi Driver",
                    released: "2026-05-14",
                    size: "88.73 MB",
                    fileId: "wifi",
                    state: "update",
                    note: null,
                  },
                  {
                    key: "audio",
                    name: "Audio (Realtek)",
                    category: "Audio",
                    device: "Realtek USB Audio",
                    installedVersion: "6.4.0.2414",
                    availableVersion: "6.3.9600.2393",
                    availableTitle: "Realtek USB Audio Driver",
                    released: "2025-03-04",
                    size: "928.91 MB",
                    fileId: "audio",
                    state: "newer",
                    note: "Windows Update or the maker already gave you a newer driver than ASUS offers, so nothing to do.",
                  },
                  {
                    key: "chipset",
                    name: "Intel chipset",
                    category: "Chipset",
                    device: "Intel(R) SMBus - 7A23",
                    installedVersion: "10.1.46.5",
                    availableVersion: "10.1.20532.8842",
                    availableTitle: "Intel Chipset driver",
                    released: "2026-07-02",
                    size: "96.73 MB",
                    fileId: "chipset",
                    state: "unknown",
                    note: "ASUS numbers this package differently from the version Windows shows.",
                  },
                ]
              : [],
            asusProblem: null,
            windowsUpdate: checked ? [] : null,
            windowsUpdateProblem: null,
            busy: null,
            elevated: true,
          });
        }
        case "drivers.installAsus":
        case "drivers.installWindowsUpdate":
          return ok({
            started: true,
            message: "The installer has started.",
            restartNeeded: false,
            status: null,
          });
        case "radio.getStatus":
          return ok(radioStatus);
        case "radio.setSettings":
          if (params?.lyrics !== undefined)
            radioStatus = {
              ...radioStatus,
              lyrics: params.lyrics
                ? { enabled: true, state: "ready", detail: "Recognises 790 songs from the stations by their lyrics, on the graphics card.", lastHeard: "and the sample words the radio played" }
                : { enabled: false, state: "off", detail: null, lastHeard: null },
            };
          radioStatus = { ...radioStatus, enabled: !!(params?.enabled ?? radioStatus.enabled) };
          radioStatus = { ...radioStatus, state: radioStatus.enabled ? "listening" : "off", sound: radioStatus.enabled, now: null };
          emitLater?.("radio.status", radioStatus);
          return ok(radioStatus);
        case "radio.nameSong": {
          if (!radioStatus.sound) throw new RpcError("invalidArgs", "Play the song first: RigControl hasn't heard any sound from the capture card in the last 10 seconds.");
          const song = { id: radioSongs.length + 1, title: String(params.title), artist: String(params.artist), album: String(params.album ?? ""), durationSeconds: null, learnedAt: new Date().toISOString() };
          radioSongs = [...radioSongs, song];
          radioStatus = { ...radioStatus, now: { ...song, positionSeconds: null }, learnedCount: radioSongs.length };
          emitLater?.("radio.status", radioStatus);
          return ok(radioStatus);
        }
        case "radio.listSongs":
          return ok(radioSongs);
        case "radio.renameSong":
          radioSongs = radioSongs.map((x) => (x.id === params.id ? { ...x, title: params.title, artist: params.artist, album: params.album ?? "" } : x));
          return ok(radioSongs);
        case "radio.forgetSong":
          radioSongs = radioSongs.filter((x) => x.id !== params.id);
          radioStatus = { ...radioStatus, learnedCount: radioSongs.length, now: radioStatus.now?.id === params.id ? null : radioStatus.now };
          emitLater?.("radio.status", radioStatus);
          return ok(radioSongs);
        case "listen.getStatus":
          return ok(listenStatus);
        case "listen.listDevices":
          return ok(listenDevices);
        case "listen.setSettings": {
          const next = { ...listenStatus.settings, ...params };
          if (next.inputId === "") next.inputId = null;
          if (next.outputId === "") next.outputId = null;
          next.gainPercent = Math.min(600, Math.max(100, next.gainPercent));
          listenStatus = { ...listenStatus, settings: next };
          refreshListen();
          return ok(listenStatus);
        }
        case "phoneSpeaker.getStatus":
          return ok(phoneSpeakerStatus);
        case "phoneSpeaker.listPhones":
          return ok(phoneSpeakerPhones);
        case "phoneSpeaker.setSettings": {
          const next = { ...phoneSpeakerStatus.settings, ...params };
          if (next.phoneId === "") next.phoneId = null;
          const phone = phoneSpeakerPhones.find((p) => p.id === next.phoneId) ?? phoneSpeakerPhones[0];
          phoneSpeakerStatus = {
            enabled: next.enabled,
            state: next.enabled ? "connecting" : "off",
            phoneName: next.enabled ? (phone?.name ?? null) : null,
            outputName: null,
            problem: null,
            settings: next,
          };
          if (next.enabled) {
            // The real link takes a second or two to come up.
            setTimeout(() => {
              if (!phoneSpeakerStatus.enabled) return;
              phoneSpeakerStatus = { ...phoneSpeakerStatus, state: "connected", outputName: "Headphones (Realtek USB Audio)" };
              emitLater("phoneSpeaker.status", phoneSpeakerStatus);
            }, 1200);
          }
          return ok(phoneSpeakerStatus);
        }
        case "phoneLog.getStatus":
        case "phoneLog.openFolder":
          return ok(phoneLogStatus);
        case "phoneLog.setSettings": {
          const next = { ...phoneLogStatus.settings, ...params };
          phoneLogStatus = {
            ...phoneLogStatus,
            enabled: next.enabled,
            state: next.enabled ? "waiting" : "off",
            outputName: next.enabled ? "Headphones (Realtek USB Audio)" : null,
            device: null,
            lastLines: next.enabled ? phoneLogStatus.lastLines : [],
            settings: next,
          };
          if (next.enabled && !phoneLogStatus.lastLines.length) {
            // The phone starts playing, then a line arrives every couple of seconds.
            phoneLogSample.forEach((line, i) =>
              setTimeout(() => {
                if (!phoneLogStatus.enabled) return;
                phoneLogStatus = { ...phoneLogStatus, state: "listening", device: "gpu", lastLines: [...phoneLogStatus.lastLines, line] };
                emitLater("phoneLog.status", phoneLogStatus);
              }, 1500 * (i + 1)),
            );
          }
          return ok(phoneLogStatus);
        }
        case "capture.getStatus":
        case "capture.openFolder":
          return ok(captureStatus);
        case "capture.setSettings":
          captureStatus = {
            ...captureStatus,
            settings: { ...captureStatus.settings, ...params },
          };
          captureStatus.replayRunning = captureStatus.settings.replayEnabled;
          return ok(captureStatus);
        case "capture.startRecording":
          captureStatus = {
            ...captureStatus,
            recording: true,
            recordingSince: new Date().toISOString(),
            recordingFile: "C:\\Users\\You\\Videos\\RigControl\\Recording.mp4",
          };
          return ok(captureStatus);
        case "capture.stopRecording":
          captureStatus = {
            ...captureStatus,
            recording: false,
            recordingSince: null,
            lastSaved: captureStatus.recordingFile,
            recordingFile: null,
          };
          return ok(captureStatus);
        case "capture.saveReplay":
          captureStatus = {
            ...captureStatus,
            lastSaved: "C:\\Users\\You\\Videos\\RigControl\\Replay.mp4",
          };
          return ok(captureStatus);
        case "app.pickFolder":
          return ok({ path: "D:\\Videos" });

        case "link.getStatus":
          return ok(link);
        case "link.startPairing": {
          const alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
          let raw = "";
          for (let i = 0; i < 20; i++) raw += alphabet[Math.floor(Math.random() * 32)];
          const groups = raw.match(/.{4}/g) ?? [];
          link = {
            ...link,
            pairingError: null,
            pairing: {
              code: groups.join("-"),
              groups,
              qrSvg: mockQr(),
              qrText: `rigcontrol://pair?relay=${link.relay}&code=${raw}`,
              expiresAt: new Date(Date.now() + 600000).toISOString(),
            },
          };
          return ok(link);
        }
        case "link.cancelPairing":
          link = { ...link, pairing: null, pairingError: null };
          return ok(link);
        case "link.resetKeys":
          link = { ...link, keysUnreadable: false, phones: [], enabled: false };
          return ok(link);
        case "link.removePhone":
          link = { ...link, phones: link.phones.filter((p) => p.id !== params?.id) };
          link = { ...link, enabled: link.phones.length > 0 };
          return ok(link);

        case "updates.getStatus":
          return ok({ ...updates, testChannelAllowed: github.maintainer, channel: github.maintainer ? updates.channel : "public" });
        case "updates.check":
          updates = { ...updates, lastCheck: new Date().toISOString() };
          return ok(updates);
        case "updates.setSettings": {
          // Like the app: development builds only for an account that may push to RigControl.
          const channel = params?.channel as "public" | "test" | undefined;
          if (channel === "test" && !github.maintainer)
            throw new RpcError("invalidArgs", "Development builds are only for GitHub accounts that may publish RigControl.");
          updates = { ...updates, autoCheck: params?.autoCheck ?? updates.autoCheck, testChannelAllowed: github.maintainer };
          if (channel === "test")
            updates = {
              ...updates,
              channel,
              switchBackPending: false,
              available: { version: "1.1.4-rc.1", size: 215000000, published: new Date().toISOString(), releaseUrl: "https://github.com/noice912/RigControl/releases", notes: "Development build (pre-release).", downgrade: false, preRelease: true },
            };
          if (channel === "public")
            updates = {
              ...updates,
              channel,
              switchBackPending: true,
              available: { version: "1.1.3", size: 214958080, published: new Date().toISOString(), releaseUrl: "https://github.com/noice912/RigControl/releases", notes: "Fixes and small improvements.", downgrade: updates.current.includes("-"), preRelease: false },
            };
          return ok(updates);
        }
        case "updates.install":
          throw new RpcError("unavailable", "The preview can't install anything.");

        case "github.getStatus":
          return ok(github);
        case "github.startSignIn":
          github = { ...github, signingIn: true, userCode: "ABCD-1234", verificationUri: "https://github.com/login/device", problem: null };
          window.setTimeout(() => {
            github = { ...github, signingIn: false, userCode: null, verificationUri: null, login: "octocat", maintainer: true };
            emitLater("github.status", structuredClone(github));
          }, 3000);
          return ok(github);
        case "github.cancelSignIn":
          github = { ...github, signingIn: false, userCode: null, verificationUri: null };
          return ok(github);
        case "github.signOut":
          github = { ...github, login: null, maintainer: false };
          dev = { ...dev, unlocked: false };
          return ok(github);
        case "github.submitReview":
          if (!github.login) throw new RpcError("unavailable", "Sign in with GitHub first.");
          return ok({ url: "https://github.com/noice912/RigControl/issues/1", number: 1 });

        case "dev.getStatus":
        case "dev.registerPc":
        case "dev.setToken":
        case "dev.forget":
        case "dev.unlock":
        case "dev.lock":
        case "dev.publishUpdate":
        case "dev.listReviews":
          // Like the app: nothing about dev mode answers unless the account may push to RigControl.
          if (!github.maintainer) throw notThere(method);
          if (method === "dev.registerPc") dev = { ...dev, registered: true, request: "RCREQ2.MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA-example" };
          if (method === "dev.setToken") dev = { ...dev, hasToken: true, enrolled: true, subject: "octocat" };
          if (method === "dev.forget") dev = { ...dev, registered: false, request: null, hasToken: false, enrolled: false, unlocked: false };
          if (method === "dev.unlock") {
            if (!dev.enrolled) throw new RpcError("unavailable", "This PC is not registered for dev mode (its Windows Hello key is missing). Register it again.");
            dev = { ...dev, unlocked: true, locksAt: new Date(Date.now() + 15 * 60000).toISOString() };
          }
          if (method === "dev.lock") dev = { ...dev, unlocked: false, locksAt: null };
          if (method === "dev.publishUpdate") throw new RpcError("unavailable", "The preview can't publish anything.");
          if (method === "dev.listReviews")
            return ok([
              { number: 3, url: "https://github.com/noice912/RigControl/issues/3", author: "someone", stars: 5, version: "1.1.2", text: "Fans are finally quiet.", createdAt: new Date().toISOString(), state: "open" },
              { number: 2, url: "https://github.com/noice912/RigControl/issues/2", author: "another", stars: 3, version: "1.1.1", text: "Good, but the lighting page is busy.", createdAt: new Date().toISOString(), state: "open" },
            ]);
          return ok(dev);
        case "nvidia.installDriver":
          return ok({ started: true, version: "621.24" });
        case "nvidia.checkDriverUpdate":
          return ok({
            installed: "621.24",
            latest: "621.24",
            newer: false,
            downloadUrl: null,
            checkedAt: new Date().toISOString(),
            error: null,
          });

        case "lighting.getStatus":
          return ok(lighting);
        case "lighting.installOpenRgb":
          lighting = {
            ...lighting,
            openRgb: {
              ...lighting.openRgb,
              installed: true,
              path: "C:\\Program Files\\OpenRGB\\OpenRGB.exe",
              version: "1.0",
            },
          };
          return ok({
            started: true,
            message:
              "The OpenRGB download page is open in your browser. Install it, then press Start OpenRGB here.",
          });
        case "lighting.startOpenRgb":
          lighting = {
            openRgb: { ...lighting.openRgb, running: true, connected: true },
            conflicts: ["Armoury Crate"],
            devices: [
              {
                id: 0,
                name: "ASUS ROG STRIX Z790-A GAMING WIFI II",
                type: "Motherboard",
                vendor: "ASUS",
                ledCount: 12,
                zones: [
                  {
                    id: 0,
                    name: "Aura Mainboard",
                    ledCount: 4,
                    ledsMin: 4,
                    ledsMax: 4,
                    resizable: false,
                  },
                  {
                    id: 1,
                    name: "Aura Addressable 1",
                    ledCount: 8,
                    ledsMin: 0,
                    ledsMax: 120,
                    resizable: true,
                  },
                ],
                modes: mockModes(),
                activeModeId: 1,
                color: "#00E5FF",
              },
              {
                id: 1,
                name: "Team Group T-Force Delta RGB DDR5",
                type: "DRAM",
                vendor: "ENE",
                ledCount: 15,
                zones: [
                  {
                    id: 0,
                    name: "DRAM",
                    ledCount: 15,
                    ledsMin: 15,
                    ledsMax: 15,
                    resizable: false,
                  },
                ],
                modes: mockModes(),
                activeModeId: 1,
                color: "#9B4DFF",
              },
              {
                id: 2,
                name: "NZXT Kraken Elite",
                type: "Cooler",
                vendor: "NZXT",
                ledCount: 24,
                zones: [
                  {
                    id: 0,
                    name: "Ring",
                    ledCount: 24,
                    ledsMin: 24,
                    ledsMax: 24,
                    resizable: false,
                  },
                ],
                modes: mockModes(),
                activeModeId: 1,
                color: "#00E5FF",
              },
              {
                id: 4,
                name: "Corsair Lighting Node Pro",
                type: "LED strip",
                vendor: "Corsair",
                ledCount: 0,
                zones: [
                  {
                    id: 0,
                    name: "Corsair RGB Header 1",
                    ledCount: 0,
                    ledsMin: 0,
                    ledsMax: 204,
                    resizable: true,
                  },
                ],
                modes: mockModes(),
                activeModeId: 1,
                color: null,
              },
              {
                id: 3,
                name: "Razer BlackWidow V4 75%",
                type: "Keyboard",
                vendor: "Razer",
                ledCount: 84,
                zones: [
                  {
                    id: 0,
                    name: "Keys",
                    ledCount: 84,
                    ledsMin: 84,
                    ledsMax: 84,
                    resizable: false,
                  },
                ],
                modes: mockModes(),
                activeModeId: 2,
                color: "#FF3DCB",
              },
            ],
          };
          return ok(lighting);
        case "lighting.setZoneSize": {
          const dev = lighting.devices.find((d) => d.id === params?.deviceId);
          const zone = dev?.zones.find((z) => z.id === params?.zone);
          if (!dev || !zone)
            throw new RpcError(
              "invalidArgs",
              "That header isn't there any more.",
            );
          if (!zone.resizable)
            throw new RpcError(
              "unavailable",
              `${zone.name} has a fixed number of lights.`,
            );
          if (
            !Number.isInteger(params.leds) ||
            params.leds < zone.ledsMin ||
            params.leds > zone.ledsMax
          )
            throw new RpcError(
              "invalidArgs",
              `${zone.name} takes ${zone.ledsMin} to ${zone.ledsMax} lights.`,
            );
          lighting = {
            ...lighting,
            devices: lighting.devices.map((d) => {
              if (d !== dev) return d;
              const zones = d.zones.map((z) =>
                z === zone ? { ...z, ledCount: params.leds } : z,
              );
              return {
                ...d,
                zones,
                ledCount: zones.reduce((n, z) => n + z.ledCount, 0),
              };
            }),
          };
          return ok(lighting);
        }
        case "lighting.setColor":
        case "lighting.setZoneColor":
        case "lighting.setMode":
        case "lighting.off":
          // "Everything at once" and "Turn all lights off" also reach the lights on the network (not a Hue Bridge).
          if (
            (method === "lighting.setColor" || method === "lighting.off") &&
            params?.deviceIds == null
          )
            netLights = {
              ...netLights,
              paired: netLights.paired.map((l) =>
                !l.joinsEverything ||
                (method === "lighting.setColor" &&
                  !(l.controls ?? netControls(l.brand)).colour.can)
                  ? l
                  : changeNetLight(
                      l,
                      method === "lighting.off"
                        ? { on: false }
                        : { color: params.color },
                    ),
              ),
            };
          lighting = {
            ...lighting,
            devices: lighting.devices.map((d) =>
              params?.deviceIds == null && params?.deviceId == null
                ? {
                    ...d,
                    color: method === "lighting.off" ? "#000000" : params.color,
                  }
                : params?.deviceIds?.includes(d.id) || params?.deviceId === d.id
                  ? { ...d, color: params.color ?? d.color }
                  : d,
            ),
          };
          return ok(lighting);
        case "lighting.listScenes":
          return ok(scenes);
        case "lighting.saveScene":
          scenes.push({ name: params.name, savedAt: new Date().toISOString() });
          return ok(scenes);
        case "lighting.applyScene":
          return ok(lighting);
        case "lighting.deleteScene":
          return ok(
            scenes.splice(
              0,
              scenes.length,
              ...scenes.filter((s) => s.name !== params.name),
            ) && scenes,
          );
      }
      throw new RpcError("unknownMethod", `Mock has no ${method}`);
    },
  };
}

function mockModes() {
  return [
    {
      id: 0,
      name: "Off",
      colorCount: 0,
      supportsSpeed: false,
      supportsBrightness: false,
      speedMin: null,
      speedMax: null,
      brightnessMin: null,
      brightnessMax: null,
    },
    {
      id: 1,
      name: "Static",
      colorCount: 1,
      supportsSpeed: false,
      supportsBrightness: true,
      speedMin: null,
      speedMax: null,
      brightnessMin: 0,
      brightnessMax: 100,
    },
    {
      id: 2,
      name: "Breathing",
      colorCount: 1,
      supportsSpeed: true,
      supportsBrightness: true,
      speedMin: 0,
      speedMax: 4,
      brightnessMin: 0,
      brightnessMax: 100,
    },
    {
      id: 3,
      name: "Spectrum cycle",
      colorCount: 0,
      supportsSpeed: true,
      supportsBrightness: true,
      speedMin: 0,
      speedMax: 4,
      brightnessMin: 0,
      brightnessMax: 100,
    },
  ];
}

// Keep the preset import used (handy when experimenting in the console).
void presetCurve;
