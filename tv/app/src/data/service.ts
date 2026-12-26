// Client of the TV service's local message port (tv/service/StatusPort.cs): IPC between the
// two apps of the package on the TV, nothing leaves the device. The messages are built and
// read by @ambilight/protocol (protocol/schemas/service); this file is the Tizen glue:
// the ports, the reply timeouts and the AppControl launch.
//
// Requests carry the launcher's own port (constants.messagePort.uiPort) as the reply port.

import {
  type MessagePortDataItem, type ServiceCommandResult, type ServiceReply,
  buildCommandRequest, buildSetCaptureRequest, buildSetOutputsRequest, buildStatusRequest, constants, parseServiceReply,
} from '@ambilight/protocol';
import type { ServiceApi, ServiceLink } from './api';
import { ServiceRecovery, isMissingServicePort } from './serviceRecovery';

const { serviceAppId } = constants.tvApp;
const { servicePort, uiPort } = constants.messagePort;
/** The port is there but the service does not answer. */
const NO_REPLY_MS = 3000;
const COMMAND_TIMEOUT_MS = 3000;
const LAUNCH_TIMEOUT_MS = 8000;

interface PendingCommand {
  id: string;
  resolve: (r: ServiceCommandResult) => void;
  timer: number;
}

export function createServiceClient(tz: TizenApi.Tizen): ServiceApi {
  const listeners = new Set<(link: ServiceLink) => void>();
  const pending: PendingCommand[] = [];
  let nextId = 1;
  let localPort: TizenApi.LocalMessagePort | null = null;
  let portError = '';
  let waitingSince = 0; // first unanswered status request, 0 when the last one was answered
  const recovery = new ServiceRecovery();
  let launching: Promise<void> | null = null;

  const emit = (link: ServiceLink) => listeners.forEach((cb) => cb(link));

  // A reply carries the id of its request. A reply without one comes from a service that
  // predates ids and answers in request order: it settles the oldest command. A reply whose
  // id is no longer pending (it timed out) is dropped instead of answering another command.
  const settle = (id: string | null, result: ServiceCommandResult) => {
    const i = id === null ? 0 : pending.findIndex((p) => p.id === id);
    if (i < 0 || i >= pending.length) return;
    const [p] = pending.splice(i, 1);
    clearTimeout(p.timer);
    p.resolve(result);
  };

  try {
    localPort = tz.messageport.requestLocalMessagePort(uiPort);
    localPort.addMessagePortListener((data) => {
      let reply: ServiceReply | null;
      try {
        reply = parseServiceReply(data);
      } catch (e) {
        console.warn('Bad reply from the service', e);
        // A malformed result can't be matched to its command; that command times out.
        return;
      }
      if (reply?.kind === 'status') {
        waitingSince = 0;
        recovery.status(performance.now(), reply.status.capture.state === 'paused');
        emit({ kind: 'up', status: reply.status });
      } else if (reply?.kind === 'result') {
        settle(reply.id, reply.result);
      }
    });
  } catch (e) {
    portError = e instanceof Error ? e.message : String(e);
  }

  // Throws NotFoundError while the service (or its port) is not up.
  const remote = () => tz.messageport.requestRemoteMessagePort(serviceAppId, servicePort);

  // Only one app-control launch at a time. A missing callback cannot leave the
  // launcher locked forever. The automatic path never sends the destructive
  // 'start' command to a service that might already be capturing.
  const launch = (command: 'start' | 'ensure-running'): Promise<void> => {
    if (launching) return launching;
    const request = new Promise<void>((resolve, reject) => {
      const timer = window.setTimeout(() => reject(new Error('Service launch timed out')), LAUNCH_TIMEOUT_MS);
      const finish = (error?: Error) => {
        clearTimeout(timer);
        if (error) reject(error); else resolve();
      };
      try {
        const control = new tz.ApplicationControl(
          'http://tizen.org/appcontrol/operation/default',
          null, null, null,
          [new tz.ApplicationControlData('command', [command])],
        );
        tz.application.launchAppControl(control, serviceAppId, () => finish(), (err) => finish(new Error(err.message)));
      } catch (e) {
        finish(e instanceof Error ? e : new Error(String(e)));
      }
    });
    launching = request.then(() => { launching = null; }, (e) => { launching = null; throw e; });
    return launching;
  };

  // One command request with a fresh id; resolves with the reply that carries that id.
  const send = (build: (id: string) => MessagePortDataItem[]) =>
    new Promise<ServiceCommandResult>((resolve) => {
      if (!localPort) return resolve({ ok: false, error: 'Message ports are unavailable' });
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch {
        return resolve({ ok: false, error: 'The service is not running' });
      }
      const entry: PendingCommand = {
        id: String(nextId++),
        resolve,
        timer: window.setTimeout(() => {
          const i = pending.indexOf(entry);
          if (i >= 0) pending.splice(i, 1);
          resolve({ ok: false, error: 'The service did not answer' });
        }, COMMAND_TIMEOUT_MS),
      };
      pending.push(entry);
      try {
        port.sendMessage(build(entry.id), localPort);
      } catch (e) {
        clearTimeout(entry.timer);
        pending.splice(pending.indexOf(entry), 1);
        resolve({ ok: false, error: e instanceof Error ? e.message : String(e) });
      }
    });

  return {
    subscribe(cb) {
      listeners.add(cb);
      return () => listeners.delete(cb);
    },

    requestStatus() {
      if (!localPort) {
        recovery.unavailable();
        emit({ kind: 'down', reason: 'unavailable', detail: portError });
        return;
      }
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch (e) {
        waitingSince = 0;
        if (isMissingServicePort(e)) {
          if (!document.hidden && recovery.missing(performance.now(), launching !== null))
            void launch('ensure-running').catch((err) => console.warn('Automatic service recovery failed', err));
        } else {
          recovery.unavailable();
        }
        emit({ kind: 'down', reason: 'not-running' });
        return;
      }
      recovery.portPresent();
      try {
        port.sendMessage(buildStatusRequest(), localPort);
      } catch (e) {
        emit({ kind: 'down', reason: 'not-responding', detail: e instanceof Error ? e.message : String(e) });
        return;
      }
      const now = Date.now();
      if (!waitingSince) waitingSince = now;
      else if (now - waitingSince > NO_REPLY_MS) emit({ kind: 'down', reason: 'not-responding' });
    },

    command: (command) => send((id) => buildCommandRequest(command, { id })),
    setOutputs: (outputs) => send((id) => buildSetOutputsRequest(outputs, { id })),
    setCapture: (capture) => send((id) => buildSetCaptureRequest(capture, { id })),

    start() {
      recovery.manualStart(performance.now());
      // An explicit Start remains meaningful even if automatic IPC recovery
      // is currently pending. Do not send concurrent AppControl requests.
      if (launching) return launching.catch(() => {}).then(() => launch('start'));
      return launch('start');
    },
  };
}
