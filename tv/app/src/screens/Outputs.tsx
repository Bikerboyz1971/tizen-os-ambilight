import '@ambilight/ui/tokens.css';
import { useEffect, useState } from 'preact/hooks';
import { BlinkIcon, Button, CheckIcon, ChipIcon, KeyHint, RefreshIcon, StatusDot, StatusPill, Switch } from '@ambilight/ui';
import type { LscTuyaOutputSettings, LscTuyaOutputStatus, OutputsStatus, ServiceOutputs } from '@ambilight/protocol';
import { Footer } from '../components/Footer';
import { type Controller, unreachable } from '../controllers';
import type { ServiceLink } from '../data';
import { EDGE_LEFT, type FocusGrid, step } from '../focus';
import { controllerRow, controllerTitle, fps } from '../status';
import {
  type EditEnd, Field, type FieldId, type HyperHdrDraft, connectionLine, draftDirty, draftOf, fieldOf, hostOf, outputsWith, settingsOf,
  useLastReply,
} from './hyperhdr';
import { Setup } from './Setup';
import type { ScreenProps } from './types';
import './outputs.css';

const TEST_MS = 8000;
const FEEDBACK_MS = 3500;
const devSetup = !window.tizen && new URLSearchParams(location.search).get('setup') === '1';

type TabMode = 'lsc' | 'legacy';
type LscFieldId = 'host' | 'deviceId' | 'localKey' | 'segments' | 'startOffset' | 'brightness' | 'saturation' | 'smoothingMs' | 'maxFps' | 'gainLeft' | 'gainTop' | 'gainRight' | 'blueLeft' | 'blueTop' | 'blueRight';

interface LscDraft {
  host: string;
  deviceId: string;
  localKey: string;
  segments: string;
  clockwise: boolean;
  startOffset: string;
  brightness: string;
  saturation: string;
  gainLeft: string;
  gainTop: string;
  gainRight: string;
  blueLeft: string;
  blueTop: string;
  blueRight: string;
  smoothingMs: string;
  maxFps: string;
  autoActivate: boolean;
}

const defaultLscDraft = (s?: LscTuyaOutputSettings): LscDraft => ({
  host: s?.host ?? '',
  deviceId: s?.deviceId ?? '',
  localKey: '',
  segments: String(s?.segments ?? 20),
  clockwise: s?.clockwise ?? true,
  startOffset: String(s?.startOffset ?? 0),
  brightness: String(Math.round((s?.brightness ?? 0.8) * 100)),
  saturation: String(Math.round((s?.saturation ?? 1.0) * 100)),
  gainLeft: String(s?.gainLeft ?? 100),
  gainTop: String(s?.gainTop ?? 100),
  gainRight: String(s?.gainRight ?? 100),
  blueLeft: String(s?.blueLeft ?? 100),
  blueTop: String(s?.blueTop ?? 100),
  blueRight: String(s?.blueRight ?? 100),
  smoothingMs: String(s?.smoothingMs ?? 180),
  maxFps: String(s?.maxFps ?? 2),
  autoActivate: s?.autoActivate ?? true,
});

const CAL_TESTS = [
  ['RVB 3 cotes', 'lsc-test-colors'], ['Blanc gauche', 'lsc-test-white-left'],
  ['Blanc haut', 'lsc-test-white-top'], ['Blanc droite', 'lsc-test-white-right'], ['Blanc 3 cotes', 'lsc-test-white-all'],
] as const;

const HDR_FIELDS: { id: FieldId; label: string; hint: string; numeric?: boolean }[] = [
  { id: 'host', label: 'Host', hint: 'IP or name of the server' },
  { id: 'port', label: 'Port', hint: 'Flatbuffers server · default 19400', numeric: true },
  { id: 'priority', label: 'Priority', hint: '50–250 · default 150', numeric: true },
];

export function Outputs(p: ScreenProps) {
  const { link, controllers } = p;
  const status = link.kind === 'up' ? link.status : null;
  const outputs: OutputsStatus | null = status?.outputs ?? null;
  const lscRuntime: LscTuyaOutputStatus | undefined = status?.lscTuya;

  const [tab, setTab] = useState<TabMode>('lsc');
  const [setupOpen, setSetupOpen] = useState(devSetup);
  const [focus, setFocus] = useState('tab-lsc');
  const [editingHdr, setEditingHdr] = useState<{ id: FieldId; before: string } | null>(null);
  const [editingLsc, setEditingLsc] = useState<{ id: LscFieldId; before: string } | null>(null);
  const [hdrDraft, setHdrDraft] = useState<HyperHdrDraft | null>(null);
  const [lscDraft, setLscDraft] = useState<LscDraft>(() => defaultLscDraft(outputs?.lscTuya));
  const [lscDirty, setLscDirty] = useState(false);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [feedback, setFeedback] = useState<string | null>(null);
  const [testUntil, setTestUntil] = useState(0);
  const [calTest, setCalTest] = useState(0);
  const [whiteBalance, setWhiteBalance] = useState(false);
  const sideFields = whiteBalance ? ([['blueLeft','Gauche'],['blueTop','Haut'],['blueRight','Droite']] as const) : ([['gainLeft','Gauche'],['gainTop','Haut'],['gainRight','Droite']] as const);
  const lastReplyAt = useLastReply(link);

  useEffect(() => {
    if (!lscDirty && !editingLsc && outputs?.lscTuya) {
      setLscDraft(defaultLscDraft(outputs.lscTuya));
    }
  }, [outputs?.lscTuya, lscDirty, editingLsc]);

  useEffect(() => {
    if (!feedback) return;
    const t = setTimeout(() => setFeedback(null), FEEDBACK_MS);
    return () => clearTimeout(t);
  }, [feedback]);

  const lscOn = !!outputs?.lscTuya?.enabled;
  const modeName = lscDraft.maxFps === '8' ? 'Turbo+ · 3' : lscDraft.maxFps === '7' ? 'Turbo · 3' : lscDraft.maxFps === '5' ? 'Rapide · 3' : lscDraft.maxFps === '6' ? 'Equilibre · 6' : 'Precis · 20';
  const hasSavedKey = !!outputs?.lscTuya?.hasLocalKey;
  const espOn = !!outputs?.esp32.enabled;
  const hdrOn = !!outputs?.hyperhdr.enabled;
  const savedHdr = outputs?.hyperhdr ?? null;
  const shownHdr: HyperHdrDraft | null = hdrDraft ?? (savedHdr ? draftOf(savedHdr) : null);
  const hdrDirty = !!(shownHdr && savedHdr && draftDirty(shownHdr, savedHdr));

  // Grille de navigation telecommande Samsung
  const grid: FocusGrid = [
    [{ id: 'tab-lsc', col: 0 }, { id: 'tab-legacy', col: 1 }, { id: 'run-setup', col: 2 }],
  ];

  if (tab === 'lsc') {
    grid.push([{ id: 'lsc-switch', col: 0 }, { id: 'lsc-auto', col: 1 }, { id: 'lsc-dir', col: 2 }]);
    grid.push([{ id: 'lf-host', col: 0 }, { id: 'lf-segments', col: 2 }]);
    grid.push([{ id: 'lf-deviceId', col: 0 }, { id: 'lf-startOffset', col: 2 }]);
    grid.push([{ id: 'lf-localKey', col: 0 }, { id: 'lf-brightness', col: 2 }]);
    grid.push([{ id: 'lf-maxFps', col: 0 }, { id: 'lf-saturation', col: 2 }]);
    grid.push([{ id: 'lf-smoothingMs', col: 2 }]);
    grid.push([{ id: 'lsc-balance', col: 2 }]);
    grid.push(sideFields.map(([id], i) => ({ id: `lf-${id}`, col: i + 1 })));
    grid.push([{ id: 'lsc-test-kind', col: 2 }]);
    grid.push([{ id: 'lsc-apply', col: 0 }, { id: 'lsc-test-conn', col: 1 }, { id: 'lsc-test-colors', col: 2 }]);
  } else {
    grid.push([{ id: 'esp-switch', col: 0 }, { id: 'hdr-switch', col: 2 }]);
    if (espOn) {
      grid.push([{ id: 'esp-blink', col: 0 }, { id: 'esp-search', col: 1 }, { id: 'hdr-host', col: 2 }]);
    } else {
      grid.push([{ id: 'hdr-host', col: 2, nav: { left: 'esp-switch' } }]);
    }
    const leftTarget = espOn ? 'esp-search' : 'esp-switch';
    grid.push([{ id: 'hdr-port', col: 2, nav: { left: leftTarget } }]);
    grid.push([{ id: 'hdr-priority', col: 2, nav: { left: leftTarget } }]);
    grid.push([{ id: 'hdr-test', col: 2, nav: { left: leftTarget } }]);
  }

  const ids = grid.flat().map((it) => it.id);
  const current = ids.includes(focus) ? focus : 'tab-lsc';
  useEffect(() => { if (current !== focus) setFocus(current); }, [current, focus]);

  const sendOutputs = async (label: string, next: ServiceOutputs): Promise<boolean> => {
    if (busy) return false;
    setBusy(label);
    setError(null);
    const r = await p.backend.service.setOutputs(next);
    setBusy(null);
    if (!r.ok) setError(r.error ?? 'Parametres refuses par le service');
    return r.ok;
  };

  const buildLscPayload = (enabled: boolean, override?: Partial<LscDraft>): LscTuyaOutputSettings | string => {
    const d = { ...lscDraft, ...override };
    const cleanIp = hostOf(d.host);
    const seg = parseInt(d.segments.trim(), 10);
    const off = parseInt(d.startOffset.trim(), 10);
    const br = parseInt(d.brightness.trim(), 10);
    const sat = parseInt(d.saturation.trim(), 10);
    const sm = parseInt(d.smoothingMs.trim(), 10);
    const mf = parseInt(d.maxFps.trim(), 10);
    const gains = [d.gainLeft, d.gainTop, d.gainRight].map(v => /^\d+$/.test(v.trim()) ? Number(v) : NaN);
    if (gains.some(v => !Number.isInteger(v) || v < 0 || v > 200)) return "Intensite par cote : 0 a 200 %.";
    const blues = [d.blueLeft, d.blueTop, d.blueRight].map(v => /^\d+$/.test(v.trim()) ? Number(v) : NaN);
    if (blues.some(v => !Number.isInteger(v) || v < 70 || v > 110)) return "Balance du bleu : 70 a 110 %.";

    if (Number.isNaN(seg) || seg < 1 || seg > 20) return 'Nombre de segments : 1 a 20.';
    if (Number.isNaN(off) || off < 0 || off >= seg) return `Point de depart : 0 a ${seg - 1}.`;
    if (Number.isNaN(br) || br < 0 || br > 100) return 'Luminosite : 0 a 100 %.';
    if (Number.isNaN(sat) || sat < 0 || sat > 200) return 'Saturation : 0 a 200 %.';
    if (Number.isNaN(sm) || sm < 0 || sm > 1000) return 'Fluidite : 0 a 1000 ms.';
    if (Number.isNaN(mf) || mf < 1 || mf > 25) return 'Frequence : 1 a 25 fps.';

    const keyTrimmed = d.localKey;
    if (keyTrimmed.length > 0 && keyTrimmed.length !== 16) {
      return 'La cle locale Tuya doit comporter exactement 16 caracteres (laisser vide pour conserver celle enregistree).';
    }
    if (enabled && !cleanIp) return 'Saisissez l’adresse IP locale du boitier LSC.';
    if (enabled && !d.deviceId.trim()) return 'Saisissez l’identifiant Tuya (Device ID).';
    if (enabled && !hasSavedKey && keyTrimmed.length !== 16) return 'Saisissez la cle locale Tuya de 16 caracteres.';

    return {
      enabled,
      host: cleanIp,
      port: outputs?.lscTuya?.port ?? 6668,
      deviceId: d.deviceId.trim(),
      ...(keyTrimmed.length === 16 ? { localKey: keyTrimmed } : {}),
      segments: seg,
      clockwise: d.clockwise,
      startOffset: off,
      brightness: br / 100,
      saturation: sat / 100,
      gainLeft: gains[0]!,
      gainTop: gains[1]!,
      gainRight: gains[2]!,
      blueLeft: blues[0]!, blueTop: blues[1]!, blueRight: blues[2]!,
      smoothingMs: sm,
      maxFps: mf,
      changeThreshold: outputs?.lscTuya?.changeThreshold ?? 10,
      autoActivate: d.autoActivate,
    };
  };

  const applyLsc = async (enable: boolean, patch?: Partial<LscDraft>): Promise<boolean> => {
    if (!outputs) return false;
    const built = buildLscPayload(enable, patch);
    if (typeof built === 'string') { setError(built); return false; }
    const ok = await sendOutputs('lsc', outputsWith(outputs, { lscTuya: built }));
    if (ok) {
      setLscDirty(false);
      setLscDraft((cur) => ({ ...cur, ...patch, localKey: '' }));
      setFeedback(enable ? 'LSC / Tuya 3.5 enregistre et actif' : 'LSC / Tuya 3.5 desactive (reglages conserves)');
    }
    return ok;
  };

  const runLscTest = async (cmd: 'lsc-test-connection' | (typeof CAL_TESTS)[number][1], msg: string) => {
    if (!lscOn || lscDirty) {
      // Connection tests must never silently turn off saved Auto TV.
      const ok = await applyLsc(true);
      if (!ok) return;
    }
    setError(null);
    setFeedback(msg);
    const r = await p.backend.service.command(cmd);
    if (!r.ok) setError(r.error ?? 'Commande refusee par le service');
  };

  const updateLscField = (id: LscFieldId, val: string) => {
    setLscDirty(true);
    setLscDraft((cur) => ({ ...cur, [id]: val }));
  };

  const endEditLsc = (how: EditEnd) => {
    if (!editingLsc) return;
    if (how === 'cancel') setLscDraft((cur) => ({ ...cur, [editingLsc.id]: editingLsc.before }));
    const prevId = `lf-${editingLsc.id}`;
    setEditingLsc(null);
    if (how === 'up' || how === 'down') {
      const next = step(grid, prevId, how);
      if (next && next !== EDGE_LEFT) setFocus(next);
    }
  };

  const endEditHdr = (how: EditEnd) => {
    if (!editingHdr) return;
    if (how === 'cancel' && hdrDraft) setHdrDraft({ ...hdrDraft, [editingHdr.id]: editingHdr.before });
    const prevId = `hdr-${editingHdr.id}`;
    setEditingHdr(null);
    if (how === 'up' || how === 'down') {
      const next = step(grid, prevId, how);
      if (next && next !== EDGE_LEFT) setFocus(next);
    }
  };

  const onOk = async (id: string) => {
    if (id === 'tab-lsc') { setTab('lsc'); setError(null); return; }
    if (id === 'tab-legacy') { setTab('legacy'); setError(null); return; }
    if (id === 'run-setup') { setSetupOpen(true); return; }

    if (id === 'lsc-switch') { await applyLsc(!lscOn); return; }
    if (id === 'lsc-auto') {
      const next = !lscDraft.autoActivate;
      setLscDraft((c) => ({ ...c, autoActivate: next }));
      setLscDirty(true);
      if (lscOn) await applyLsc(true, { autoActivate: next });
      return;
    }
    if (id === 'lsc-dir') {
      const next = !lscDraft.clockwise;
      setLscDraft((c) => ({ ...c, clockwise: next }));
      setLscDirty(true);
      if (lscOn) await applyLsc(true, { clockwise: next });
      return;
    }
    if (id === 'lf-maxFps') {
      const next = lscDraft.maxFps === '6' ? '5' : lscDraft.maxFps === '5' ? '7' : lscDraft.maxFps === '7' ? '8' : lscDraft.maxFps === '8' ? '2' : '6';
      setLscDraft((c) => ({ ...c, maxFps: next }));
      setLscDirty(true);
      if (lscOn) await applyLsc(true, { maxFps: next });
      return;
    }
    if (id === 'lsc-apply') { await applyLsc(true); return; }
    if (id === 'lsc-test-conn') { await runLscTest('lsc-test-connection', 'Test de connexion TCP 6668 / session Tuya 3.5…'); return; }
    if (id === 'lsc-balance') { setWhiteBalance(v => !v); return; }
    if (id === 'lsc-test-kind') { setCalTest(v => (v+1)%CAL_TESTS.length); return; }
    if (id === 'lsc-test-colors') { const test = CAL_TESTS[calTest]!; await runLscTest(test[1], `Test ${test[0]}…`); return; }
    if (id.startsWith('lf-')) {
      const fid = id.slice(3) as LscFieldId;
      setError(null);
      setEditingLsc({ id: fid, before: lscDraft[fid] });
      return;
    }

    // Actions ESP32 / HyperHDR existantes preservees
    if (id === 'esp-switch' && outputs) {
      await sendOutputs('esp', outputsWith(outputs, { esp32: { enabled: !espOn } }));
    } else if (id === 'esp-blink') {
      const targets = controllers.filter((c) => c.present && !unreachable(c));
      if (!targets.length) { setError('Aucun controleur ESP32 ne repond.'); return; }
      setFeedback('Clignotement ESP32…');
      await Promise.allSettled(targets.map((c) => p.backend.esp32(c.host).identify()));
    } else if (id === 'esp-search') {
      setFeedback('Recherche UDP…');
      await p.backend.service.command('rediscover');
    } else if (id === 'hdr-switch' && outputs && shownHdr) {
      if (hdrOn) await sendOutputs('hdr', outputsWith(outputs, { hyperhdr: { ...outputs.hyperhdr, enabled: false } }));
      else {
        const s = settingsOf(shownHdr, true);
        if (typeof s === 'string') setError(s);
        else if (await sendOutputs('hdr', outputsWith(outputs, { hyperhdr: s }))) setTestUntil(Date.now() + TEST_MS);
      }
    } else if (id === 'hdr-test' && outputs && shownHdr) {
      if (hdrOn && !hdrDirty) { setTestUntil(Date.now() + TEST_MS); return; }
      const s = settingsOf(shownHdr, true);
      if (typeof s === 'string') setError(s);
      else if (await sendOutputs('hdr', outputsWith(outputs, { hyperhdr: s }))) setTestUntil(Date.now() + TEST_MS);
    } else if (id.startsWith('hdr-') && shownHdr) {
      const fid = id.slice(4) as FieldId;
      if (!hdrDraft) setHdrDraft(shownHdr);
      setEditingHdr({ id: fid, before: shownHdr[fid] });
    }
  };

  if (setupOpen) {
    return <Setup {...p} inline onClose={() => { setSetupOpen(false); setFocus('run-setup'); }} />;
  }

  p.bindKeys((key) => {
    if (editingLsc || editingHdr) return true;
    if (key === 'ok') { void onOk(current); return true; }
    if (key === 'back') return false;
    const next = step(grid, current, key);
    if (next === EDGE_LEFT) return 'rail';
    if (next) setFocus(next);
    return true;
  });

  const f = (id: string) => p.active && current === id;
  const lscActive = lscRuntime && lscRuntime.enabled ? lscRuntime : null;
  const lscTone = !lscActive ? 'off' : lscActive.sessionReady ? 'ok' : lscActive.lastError ? 'bad' : 'warn';
  const lscStateTitle = !lscActive
    ? 'Desactive'
    : lscActive.sessionReady
      ? `Connecte · Session Tuya 3.5 active (${lscActive.endpoint})`
      : lscActive.connected
        ? `Negociation de session 3.5… (${lscActive.endpoint})`
        : `Hors ligne (${lscActive.endpoint})`;
  const ms = (n: number | null | undefined) => n == null ? '—' : `${n} ms`;
  const liveCadence = lscActive?.effectiveGroups === undefined ? null : `${lscActive.effectiveGroups} groupes actifs · intervalle ${ms(lscActive.intervalMs)} / reel ${ms(lscActive.actualIntervalMs)}`;
  const liveLatency = lscActive?.effectiveGroups === undefined ? null : `Capture→envoi ${ms(lscActive.frameAgeMs)} · TCP ${ms(lscActive.writeMs)} · reponse ${ms(lscActive.replyMs)} · test ${ms(lscActive.calibrationMs)}`;
  const lscDiag = lscActive
    ? `Trames envoyees : ${lscActive.framesSent} · Commandes DPS 61 : ${lscActive.commandsSent} · Ignorees : ${lscActive.framesDropped} · Erreurs 904/905/914 : ${lscActive.err904} / ${lscActive.err905} / ${lscActive.err914}${lscActive.lastError ? ` · ${lscActive.lastError}` : ''}`
    : 'Saisissez IP, Device ID et Cle locale (stockee uniquement dans le repertoire prive de la TV).';

  const esp = status?.esp32;
  const listed = !esp?.enabled ? [] : controllers.filter((c) => c.present === esp.hosts.length > 0);
  const connHdr = connectionLine(link, lastReplyAt, Date.now() < testUntil);

  return (
    <main class={`main outputs${tab === 'lsc' ? ' outputs-lsc' : ''}`}>
      <header class="header">
        <div class="header-titles">
          <h1>Outputs · Controleurs</h1>
          <p class="subtitle">Type de controleur : LSC / Tuya 3.5 direct ou ESP32 / HyperHDR</p>
        </div>
        <div class="out-header-aside">
          <Button variant={tab === 'lsc' ? 'primary' : undefined} focused={f('tab-lsc')} tabIndex={-1}>LSC / Tuya 3.5</Button>
          <Button variant={tab === 'legacy' ? 'primary' : undefined} focused={f('tab-legacy')} tabIndex={-1}>ESP32 & HyperHDR</Button>
          <Button focused={f('run-setup')} icon={<RefreshIcon size={22} />} tabIndex={-1}>Assistant</Button>
        </div>
      </header>

      {error && <p class="out-error" role="alert">{error}</p>}
      {feedback && !error && <div class="out-chip"><span class="out-chip-check"><CheckIcon size={20} /></span>{feedback}</div>}

      {tab === 'lsc' ? (
        <div class="out-cards">
          <section class="out-card" aria-labelledby="out-lsc-conn">
            <div class="out-card-head">
              <span class="out-icon"><ChipIcon size={34} /></span>
              <div class="out-card-titles">
                <h2 id="out-lsc-conn">LSC / Tuya 3.5 (Connexion & Securite)</h2>
                <span class="out-card-sub">TCP 6668 local · AES-128-GCM · Cle locale masquee</span>
              </div>
              <div class={`out-switch${f('lsc-switch') ? ' focused' : ''}`} role="switch" aria-checked={lscOn}>
                <Switch on={lscOn} accent />
              </div>
            </div>

            <div class="out-fields">
              <Field id="lf-host" label="Adresse IP boitier LSC" hint="Ex. IP locale 2.4 GHz sur le meme routeur"
                value={lscDraft.host} focused={f('lf-host')} editing={editingLsc?.id === 'host'}
                onInput={(v) => updateLscField('host', v)} onEnd={endEditLsc} />
              <Field id="lf-deviceId" label="Identifiant Tuya" hint="Device ID du controleur LSC"
                value={lscDraft.deviceId} focused={f('lf-deviceId')} editing={editingLsc?.id === 'deviceId'}
                onInput={(v) => updateLscField('deviceId', v)} onEnd={endEditLsc} />
              <Field id="lf-localKey" label="Cle locale Tuya" masked maxLen={16}
                hint={hasSavedKey ? 'Cle deja enregistree · laisser vide pour la garder' : '16 caracteres exacts requis'}
                value={lscDraft.localKey} focused={f('lf-localKey')} editing={editingLsc?.id === 'localKey'}
                onInput={(v) => updateLscField('localKey', v)} onEnd={endEditLsc} />
              <div class={`out-field${f('lf-maxFps') ? ' focused' : ''}`}>
                <div class="out-field-text">
                  <span class="out-field-label">Mode de rendu</span>
                  <span class="out-field-hint">OK : Precis, Equilibre, Rapide, Turbo, Turbo+ TEST (5,5 a 7)</span>
                </div>
                <Button focused={f('lf-maxFps')} tabIndex={-1}>{modeName}</Button>
              </div>
            </div>

            <div class="out-conn" role="status">
              <StatusDot tone={lscTone} />
              <span class="out-conn-text">
                <span class={`out-conn-title tone-${lscTone}`}>{lscStateTitle}</span>
                {liveCadence && <span class="out-card-sub"><strong>{liveCadence}</strong></span>}
                {liveLatency && <span class="out-card-sub">{liveLatency}</span>}
                <span class="out-card-sub">{lscDiag}</span>
              </span>
            </div>

            <div class="out-buttons">
              <Button variant="primary" block focused={f('lsc-apply')} tabIndex={-1}>
                {busy === 'lsc' ? 'Enregistrement…' : 'Enregistrer & Activer'}
              </Button>
              <Button block focused={f('lsc-test-conn')} icon={<RefreshIcon size={22} />} tabIndex={-1}>Tester connexion</Button>
            </div>
          </section>

          <section class="out-card" aria-labelledby="out-lsc-cal">
            <div class="out-card-head">
              <div class="out-card-titles">
                <h2 id="out-lsc-cal">Calibration & Rendu Bandeau</h2>
                <span class="out-card-sub">Ruban 3 cotes : gauche, haut, droite (sans bas)</span>
              </div>
              <Button focused={f('lsc-auto')} tabIndex={-1}>
                Auto TV : {lscDraft.autoActivate ? 'Oui' : 'Non'}
              </Button>
              <Button focused={f('lsc-dir')} tabIndex={-1}>
                Sens : {lscDraft.clockwise ? 'Horaire' : 'Anti-horaire'}
              </Button>
            </div>

            <div class="out-fields">
              <Field id="lf-segments" label="Nombre de segments" numeric hint="1–20 zones independantes (ex. 20)"
                value={lscDraft.segments} focused={f('lf-segments')} editing={editingLsc?.id === 'segments'}
                onInput={(v) => updateLscField('segments', v)} onEnd={endEditLsc} />
              <Field id="lf-startOffset" label="Point de depart" numeric hint="Decalage zone 1 (0 = bas gauche si horaire)"
                value={lscDraft.startOffset} focused={f('lf-startOffset')} editing={editingLsc?.id === 'startOffset'}
                onInput={(v) => updateLscField('startOffset', v)} onEnd={endEditLsc} />
              <Field id="lf-brightness" label="Luminosite (%)" numeric hint="0–100 %"
                value={lscDraft.brightness} focused={f('lf-brightness')} editing={editingLsc?.id === 'brightness'}
                onInput={(v) => updateLscField('brightness', v)} onEnd={endEditLsc} />
              <Field id="lf-saturation" label="Saturation (%)" numeric hint="0–200 % (100 = neutre)"
                value={lscDraft.saturation} focused={f('lf-saturation')} editing={editingLsc?.id === 'saturation'}
                onInput={(v) => updateLscField('saturation', v)} onEnd={endEditLsc} />
              <Field id="lf-smoothingMs" label="Fluidite / Lissage (ms)" numeric hint="0–1000 ms (180 ms conseille)"
                value={lscDraft.smoothingMs} focused={f('lf-smoothingMs')} editing={editingLsc?.id === 'smoothingMs'}
                onInput={(v) => updateLscField('smoothingMs', v)} onEnd={endEditLsc} />
            </div>

            <Button focused={f('lsc-balance')} tabIndex={-1}>{whiteBalance ? 'Balance des blancs · Bleu 70–110 %' : 'Intensite par cote · 0–200 %'} (OK)</Button>
            <div class="lsc-gains" aria-label={whiteBalance ? "Balance bleu, 100 % neutre" : "Intensite par cote, 100 % neutre"}>
              {sideFields.map(([id, label]) =>
                <Field key={id} id={`lf-${id}`} label={label + ' (%)'} hint={whiteBalance ? "70–110" : "0–200"} numeric maxLen={3}
                  value={lscDraft[id]} focused={f(`lf-${id}`)} editing={editingLsc?.id === id}
                  onInput={(v) => updateLscField(id, v)} onEnd={endEditLsc} />)}
            </div>
            <Button focused={f('lsc-test-kind')} tabIndex={-1}>Motif : {CAL_TESTS[calTest]![0]} (OK)</Button>
            <div class="out-buttons lsc-test-row">
              <Button block focused={f('lsc-test-colors')} icon={<BlinkIcon size={22} />} tabIndex={-1}>
                Tester couleurs des zones ({lscDraft.maxFps === '8' ? 'court' : '6 s'})
              </Button>
            </div>
          </section>
        </div>
      ) : (
        <div class="out-cards">
          <section class="out-card" aria-labelledby="out-esp">
            <div class="out-card-head">
              <span class="out-icon"><ChipIcon size={34} /></span>
              <div class="out-card-titles">
                <h2 id="out-esp">LED controllers (ESP32)</h2>
                <span class="out-card-sub">{espOn ? 'Decouverte automatique UDP 9003' : 'Desactive'}</span>
              </div>
              <div class={`out-switch${f('esp-switch') ? ' focused' : ''}`} role="switch" aria-checked={espOn}>
                <Switch on={espOn} accent />
              </div>
            </div>
            {espOn && (
              <>
                <ul class="out-controllers">
                  {listed.length ? listed.slice(0, 3).map((c, i) => (
                    <ControllerItem key={c.host} c={c} title={controllerTitle(i, listed.length)} link={link} />
                  )) : (
                    <li class="out-controller out-empty"><span class="out-empty-title">Aucun ESP32 detecte</span></li>
                  )}
                </ul>
                <div class="out-buttons">
                  <Button block focused={f('esp-blink')} icon={<BlinkIcon size={24} />} tabIndex={-1}>Blink</Button>
                  <Button block focused={f('esp-search')} icon={<RefreshIcon size={24} />} tabIndex={-1}>Search again</Button>
                </div>
              </>
            )}
          </section>

          <section class="out-card" aria-labelledby="out-hdr">
            <div class="out-card-head">
              <div class="out-card-titles">
                <h2 id="out-hdr">HyperHDR</h2>
                <span class="out-card-sub">Serveur externe FlatBuffers TCP</span>
              </div>
              <div class={`out-switch${f('hdr-switch') ? ' focused' : ''}`} role="switch" aria-checked={hdrOn}>
                <Switch on={hdrOn} accent />
              </div>
            </div>
            <div class="out-fields">
              {HDR_FIELDS.map((it) => (
                <Field key={it.id} id={`hdr-${it.id}`} label={it.label} hint={it.hint} numeric={it.numeric}
                  value={shownHdr?.[it.id] ?? ''}
                  pending={!!(shownHdr && savedHdr && fieldOf(shownHdr, it.id) !== draftOf(savedHdr)[it.id])}
                  focused={f(`hdr-${it.id}`)} editing={editingHdr?.id === it.id}
                  onInput={(v) => setHdrDraft({ ...(hdrDraft ?? shownHdr!), [it.id]: v })} onEnd={endEditHdr} />
              ))}
            </div>
            <div class="out-conn" role="status">
              <StatusDot tone={connHdr.tone} />
              <span class="out-conn-text">
                <span class={`out-conn-title tone-${connHdr.tone}`}>{connHdr.title}</span>
                <span class="out-card-sub">{connHdr.detail}</span>
              </span>
              <Button focused={f('hdr-test')} tabIndex={-1}>Apply & test</Button>
            </div>
          </section>
        </div>
      )}

      <Footer>
        {(editingLsc || editingHdr) ? (
          <>
            <KeyHint k="OK">Valider</KeyHint>
            <KeyHint k="↩">Annuler</KeyHint>
            <KeyHint k="▲▼">Champ suivant</KeyHint>
          </>
        ) : (
          <>
            <KeyHint k="OK">Action / Editer</KeyHint>
            <KeyHint k="◀▶▲▼">Naviguer</KeyHint>
            <KeyHint k="↩">Menu</KeyHint>
          </>
        )}
        <span class="footer-note">Service Tizen autonome en arriere-plan (meme interface fermee)</span>
      </Footer>
    </main>
  );
}

function ControllerItem({ c, title, link }: { c: Controller; title: string; link: ServiceLink }) {
  const status = link.kind === 'up' ? link.status : null;
  const row = controllerRow(c, title, status, null);
  const value = row.value === 'Streaming' && status ? `Streaming · ${Math.round(+fps(status.capture))} fps` : row.value;
  return (
    <li class="out-controller compact">
      <div class="out-controller-head">
        <div class="out-card-titles">
          <span class="out-controller-name">{title}</span>
          <span class="out-card-sub">{c.host}</span>
        </div>
        <StatusPill tone={row.tone}>{value}</StatusPill>
      </div>
    </li>
  );
}