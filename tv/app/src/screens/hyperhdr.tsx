import { useEffect, useRef } from 'preact/hooks';
import type { HyperHdrOutputSettings, HyperHdrOutputSettingsInEffect, OutputsStatus, ServiceOutputs } from '@ambilight/protocol';
import type { ServiceLink } from '../data';
import type { Tone } from '../status';
import './outputs.css';

export interface HyperHdrDraft {
  host: string;
  port: string;
  priority: string;
}

export type FieldId = keyof HyperHdrDraft;

export const draftOf = (h: HyperHdrOutputSettingsInEffect): HyperHdrDraft => ({
  host: h.host, port: String(h.port), priority: String(h.priority),
});

export const hostOf = (typed: string) => typed.trim().replace(/[,\u060C\u066B\u3002\uFF0E\uFF61]/g, '.');

export const fieldOf = (d: HyperHdrDraft, id: FieldId) => (id === 'host' ? hostOf(d.host) : d[id].trim());

export const draftDirty = (d: HyperHdrDraft, h: HyperHdrOutputSettingsInEffect) => {
  const now = draftOf(h);
  return (['host', 'port', 'priority'] as const).some((id) => fieldOf(d, id) !== now[id]);
};

export function settingsOf(d: HyperHdrDraft, enabled: boolean): HyperHdrOutputSettings | string {
  const port = d.port.trim();
  const priority = d.priority.trim();
  if (!/^\d+$/.test(port)) return 'The port must be a number, 19400 by default.';
  if (!/^\d+$/.test(priority)) return 'The priority must be a number from 50 to 250.';
  return { enabled, host: hostOf(d.host), port: +port, priority: +priority };
}

export const outputsWith = (o: OutputsStatus, change: Partial<ServiceOutputs>): ServiceOutputs => ({
  esp32: change.esp32 ?? { enabled: o.esp32.enabled },
  hyperhdr: change.hyperhdr
    ? { ...change.hyperhdr, fullFrame: change.hyperhdr.fullFrame ?? o.hyperhdr.fullFrame }
    : { ...o.hyperhdr },
  ...(change.lscTuya !== undefined
    ? { lscTuya: change.lscTuya }
    : o.lscTuya !== undefined
      ? { lscTuya: { ...o.lscTuya } }
      : {}),
});

export type EditEnd = 'commit' | 'cancel' | 'up' | 'down';

const KEY_DONE = 65376;
const KEY_CANCEL = 65385;

export interface FieldProps {
  id: string;
  label: string;
  hint: string;
  value: string;
  numeric?: boolean;
  masked?: boolean;
  maxLen?: number;
  focused: boolean;
  editing: boolean;
  pending?: boolean;
  onInput: (value: string) => void;
  onEnd: (how: EditEnd) => void;
}

export function Field(p: FieldProps) {
  const ref = useRef<HTMLInputElement>(null);
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    if (p.editing && document.activeElement !== el) {
      el.focus();
      const end = el.value.length;
      try { el.setSelectionRange(end, end); } catch { /* password/input */ }
    } else if (!p.editing && document.activeElement === el) {
      el.blur();
    }
  }, [p.editing]);

  const onKeyDown = (e: KeyboardEvent) => {
    e.stopPropagation();
    if (!p.editing) return;
    let how: EditEnd | null = null;
    switch (e.keyCode) {
      case 13: case KEY_DONE: how = 'commit'; break;
      case 27: case 10009: case KEY_CANCEL: how = 'cancel'; break;
      case 38: how = 'up'; break;
      case 40: how = 'down'; break;
    }
    if (how) {
      e.preventDefault();
      p.onEnd(how);
    }
  };

  // Preact 11 discriminates the input attributes by the literal input type.
  const inputProps = {
    ref,
    id: p.id,
    class: 'out-input ui-num',
    inputMode: p.numeric ? 'numeric' as const : 'url' as const,
    autocomplete: 'off',
    spellcheck: false,
    maxLength: p.maxLen ?? (p.numeric ? 5 : 253),
    value: p.value,
    tabIndex: -1,
    'aria-describedby': `${p.id}-hint`,
    onInput: (e: Event) => p.onInput((e.currentTarget as HTMLInputElement).value),
    onKeyDown,
    onBlur: () => { if (p.editing) p.onEnd('commit'); },
  };

  return (
    <div class={`out-field${p.focused ? ' focused' : ''}${p.editing ? ' editing' : ''}`}>
      <div class="out-field-text">
        <label for={p.id} class="out-field-label">{p.label}{p.pending && <span class="out-pending"> · non applique</span>}</label>
        <span id={`${p.id}-hint`} class="out-field-hint">{p.hint}</span>
      </div>
      {p.masked ? <input {...inputProps} type="password" /> : <input {...inputProps} type="text" />}
    </div>
  );
}

export interface ConnectionLine {
  tone: Tone;
  title: string;
  detail: string;
}

export function connectionLine(link: ServiceLink, lastReplyAt: number, watching: boolean): ConnectionLine {
  if (link.kind !== 'up') return { tone: 'off', title: 'Unknown', detail: 'The Ambilight service is not running' };
  const h = link.status.hyperhdr;
  if (!h.enabled) return { tone: 'off', title: 'Off', detail: 'Nothing is sent to the server' };
  if (h.connected && h.replies > 0) {
    const s = lastReplyAt ? Math.max(0, Math.round((Date.now() - lastReplyAt) / 1000)) : -1;
    return { tone: 'ok', title: 'Connected · answering', detail: s >= 0 ? `${h.endpoint} · last reply ${s} s ago` : h.endpoint };
  }
  if (h.connected) return { tone: 'warn', title: 'Connected · no reply yet', detail: h.endpoint };
  if (h.lastError && !watching) return { tone: 'bad', title: 'Not connected', detail: `${h.endpoint} · ${h.lastError}` };
  return { tone: 'warn', title: 'Connecting…', detail: h.endpoint };
}

export function useLastReply(link: ServiceLink): number {
  const ref = useRef({ replies: -1, at: 0 });
  const h = link.kind === 'up' ? link.status.hyperhdr : null;
  const replies = h && h.enabled ? h.replies : -1;
  const r = ref.current;
  if (replies < 0) { r.replies = -1; r.at = 0; }
  else if (replies !== r.replies) {
    if (r.replies >= 0 && replies > r.replies) r.at = Date.now();
    r.replies = replies;
  }
  return r.at;
}