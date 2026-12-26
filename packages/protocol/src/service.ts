import { constants } from './generated/constants.ts'
import { CaptureDelaySourceValues, CaptureFailureValues, CaptureStateValues, OutputsSourceValues, ServiceCommandValues } from './generated/types.ts'
import type { LscTuyaOutputSettings, ServiceCaptureSettings, ServiceCommand, ServiceCommandResult, ServiceOutputs, ServiceStatus } from './generated/types.ts'

export interface MessagePortDataItem {
  key: string
  value: string | string[] | number[] | number[][]
}

export type ServiceReply =
  | { kind: 'status'; status: ServiceStatus }
  | { kind: 'result'; id: string | null; result: ServiceCommandResult }

export interface CommandRequestOptions {
  id?: string
}

export const MAX_COMMAND_ID_LENGTH = 64

export class ServiceReplyError extends Error {
  readonly reply: ServiceReply['kind'] | null

  constructor(message: string, reply: ServiceReply['kind'] | null = null) {
    super(message)
    this.name = 'ServiceReplyError'
    this.reply = reply
  }
}

const mp = constants.messagePort

export function buildStatusRequest(): MessagePortDataItem[] {
  return [{ key: mp.requestKey, value: 'status' }]
}

export function buildCommandRequest(command: ServiceCommand, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  if (!(ServiceCommandValues as readonly string[]).includes(command)) {
    throw new TypeError(`Unknown service command: ${String(command)}`)
  }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: command },
    ...idItem(options.id),
  ]
}

function sanitizeLscTuya(lsc: LscTuyaOutputSettings): LscTuyaOutputSettings {
  if (typeof lsc.enabled !== 'boolean') throw new TypeError('outputs.lscTuya.enabled must be a boolean')
  if (typeof lsc.host !== 'string') throw new TypeError('outputs.lscTuya.host must be a string')
  if (typeof lsc.port !== 'number') throw new TypeError('outputs.lscTuya.port must be a number')
  return {
    enabled: lsc.enabled,
    host: lsc.host,
    port: lsc.port,
    ...(lsc.deviceId !== undefined ? { deviceId: lsc.deviceId } : {}),
    ...(lsc.localKey !== undefined && lsc.localKey.length > 0 ? { localKey: lsc.localKey } : {}),
    ...(lsc.segments !== undefined ? { segments: lsc.segments } : {}),
    ...(lsc.clockwise !== undefined ? { clockwise: lsc.clockwise } : {}),
    ...(lsc.startOffset !== undefined ? { startOffset: lsc.startOffset } : {}),
    ...(lsc.brightness !== undefined ? { brightness: lsc.brightness } : {}),
    ...(lsc.saturation !== undefined ? { saturation: lsc.saturation } : {}),
    ...(lsc.gainLeft !== undefined ? { gainLeft: lsc.gainLeft } : {}),
    ...(lsc.gainTop !== undefined ? { gainTop: lsc.gainTop } : {}),
    ...(lsc.gainRight !== undefined ? { gainRight: lsc.gainRight } : {}),
    ...(lsc.blueLeft !== undefined ? { blueLeft: lsc.blueLeft } : {}),
    ...(lsc.blueTop !== undefined ? { blueTop: lsc.blueTop } : {}),
    ...(lsc.blueRight !== undefined ? { blueRight: lsc.blueRight } : {}),
    ...(lsc.smoothingMs !== undefined ? { smoothingMs: lsc.smoothingMs } : {}),
    ...(lsc.maxFps !== undefined ? { maxFps: lsc.maxFps } : {}),
    ...(lsc.changeThreshold !== undefined ? { changeThreshold: lsc.changeThreshold } : {}),
    ...(lsc.autoActivate !== undefined ? { autoActivate: lsc.autoActivate } : {}),
  }
}

export function buildSetOutputsRequest(outputs: ServiceOutputs, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  const { esp32, hyperhdr, lscTuya } = outputs ?? ({} as Partial<ServiceOutputs>)
  if (typeof esp32?.enabled !== 'boolean') throw new TypeError('outputs.esp32.enabled must be a boolean')
  if (typeof hyperhdr?.enabled !== 'boolean') throw new TypeError('outputs.hyperhdr.enabled must be a boolean')
  if (typeof hyperhdr.host !== 'string') throw new TypeError('outputs.hyperhdr.host must be a string')
  if (typeof hyperhdr.port !== 'number') throw new TypeError('outputs.hyperhdr.port must be a number')
  if (hyperhdr.priority !== undefined && typeof hyperhdr.priority !== 'number') {
    throw new TypeError('outputs.hyperhdr.priority must be a number')
  }
  if (hyperhdr.fullFrame !== undefined && typeof hyperhdr.fullFrame !== 'boolean') {
    throw new TypeError('outputs.hyperhdr.fullFrame must be a boolean')
  }
  const payload: ServiceOutputs = {
    esp32: { enabled: esp32.enabled },
    hyperhdr: {
      enabled: hyperhdr.enabled,
      host: hyperhdr.host,
      port: hyperhdr.port,
      ...(hyperhdr.priority !== undefined ? { priority: hyperhdr.priority } : {}),
      ...(hyperhdr.fullFrame !== undefined ? { fullFrame: hyperhdr.fullFrame } : {}),
    },
    ...(lscTuya !== undefined ? { lscTuya: sanitizeLscTuya(lscTuya) } : {}),
  }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: 'set-outputs' },
    { key: mp.outputsKey, value: JSON.stringify(payload) },
    ...idItem(options.id),
  ]
}

export const CAPTURE_DELAY_MS = { min: 20, max: 100 } as const

export function buildSetCaptureRequest(capture: ServiceCaptureSettings, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  const delayMs = capture?.delayMs
  if (delayMs !== null && !(Number.isInteger(delayMs) && delayMs >= CAPTURE_DELAY_MS.min && delayMs <= CAPTURE_DELAY_MS.max)) {
    throw new TypeError(`capture.delayMs must be null or an integer from ${CAPTURE_DELAY_MS.min} to ${CAPTURE_DELAY_MS.max}`)
  }
  const payload: ServiceCaptureSettings = { delayMs }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: 'set-capture' },
    { key: mp.captureKey, value: JSON.stringify(payload) },
    ...idItem(options.id),
  ]
}

function idItem(id: string | undefined): MessagePortDataItem[] {
  if (id === undefined) return []
  if (typeof id !== 'string' || id.length > MAX_COMMAND_ID_LENGTH) {
    throw new TypeError(`Command id must be a string of at most ${MAX_COMMAND_ID_LENGTH} characters`)
  }
  return [{ key: mp.idKey, value: id }]
}

export function parseServiceReply(data: readonly MessagePortDataItem[]): ServiceReply | null {
  const status = data.find((item) => item.key === mp.statusKey)
  const result = data.find((item) => item.key === mp.resultKey)
  if (status && result) throw new ServiceReplyError(`Reply has both "${mp.statusKey}" and "${mp.resultKey}"`)
  if (status) return { kind: 'status', status: tagged('status', () => parseServiceStatus(stringValue(status))) }
  if (result) {
    const idEntry = data.find((item) => item.key === mp.idKey)
    const id = idEntry ? tagged('result', () => stringValue(idEntry)) : null
    return { kind: 'result', id, result: tagged('result', () => parseCommandResult(stringValue(result))) }
  }
  return null
}

export function parseServiceStatus(json: string): ServiceStatus {
  return tagged('status', () => checkServiceStatus(parseObject(json, 'status')))
}

export function parseCommandResult(json: string): ServiceCommandResult {
  return tagged('result', () => checkCommandResult(parseObject(json, 'result')))
}

type Json = Record<string, unknown>

function checkServiceStatus(s: Json): ServiceStatus {
  expect(s.version === null || typeof s.version === 'string', 'status.version')
  expect(Array.isArray(s.configWarnings) && s.configWarnings.every((w) => typeof w === 'string'), 'status.configWarnings')

  const c = object(s.capture, 'status.capture')
  expect(oneOf(c.state, CaptureStateValues), 'status.capture.state')
  expect(c.failure === null || oneOf(c.failure, CaptureFailureValues), 'status.capture.failure')
  expect(c.error === null || typeof c.error === 'string', 'status.capture.error')
  expect(typeof c.failedAttempts === 'number', 'status.capture.failedAttempts')
  expect(typeof c.frames === 'number', 'status.capture.frames')
  expect(c.rgb === undefined || (typeof c.rgb === 'string' && typeof c.h === 'number' && typeof c.v === 'number'), 'status.capture.rgb')

  if (s.captureSettings !== undefined) {
    const cs = object(s.captureSettings, 'status.captureSettings')
    expect(typeof cs.delayMs === 'number' && typeof cs.defaultDelayMs === 'number', 'status.captureSettings delays')
    expect(oneOf(cs.source, CaptureDelaySourceValues), 'status.captureSettings.source')
    expect(cs.model === null || typeof cs.model === 'string', 'status.captureSettings.model')
  }

  const e = object(s.esp32, 'status.esp32')
  expect(typeof e.enabled === 'boolean', 'status.esp32.enabled')
  if (e.enabled) {
    expect(Array.isArray(e.hosts) && e.hosts.every((h) => typeof h === 'string'), 'status.esp32.hosts')
    expect(typeof e.framesSent === 'number' && typeof e.sendErrors === 'number', 'status.esp32 counters')
  }

  const h = object(s.hyperhdr, 'status.hyperhdr')
  expect(typeof h.enabled === 'boolean', 'status.hyperhdr.enabled')
  if (h.enabled) {
    expect(typeof h.endpoint === 'string' && typeof h.connected === 'boolean', 'status.hyperhdr')
  }

  const o = object(s.outputs, 'status.outputs')
  expect(oneOf(o.source, OutputsSourceValues), 'status.outputs.source')
  expect(typeof object(o.esp32, 'status.outputs.esp32').enabled === 'boolean', 'status.outputs.esp32.enabled')
  const oh = object(o.hyperhdr, 'status.outputs.hyperhdr')
  expect(typeof oh.enabled === 'boolean' && typeof oh.host === 'string', 'status.outputs.hyperhdr')
  expect(typeof oh.port === 'number' && typeof oh.priority === 'number', 'status.outputs.hyperhdr port / priority')
  return s as unknown as ServiceStatus
}

function checkCommandResult(r: Json): ServiceCommandResult {
  expect(typeof r.ok === 'boolean', 'result.ok')
  expect(r.error === null || typeof r.error === 'string', 'result.error')
  return r as unknown as ServiceCommandResult
}

function tagged<T>(reply: ServiceReply['kind'], read: () => T): T {
  try {
    return read()
  } catch (e) {
    throw e instanceof ServiceReplyError && e.reply === null ? new ServiceReplyError(e.message, reply) : e
  }
}

function stringValue(item: MessagePortDataItem): string {
  if (typeof item.value !== 'string') throw new ServiceReplyError(`"${item.key}" is not a string`)
  return item.value
}

function parseObject(json: string, what: string): Json {
  let value: unknown
  try {
    value = JSON.parse(json)
  } catch (e) {
    throw new ServiceReplyError(`${what} is not JSON: ${e instanceof Error ? e.message : String(e)}`)
  }
  return object(value, what)
}

function object(value: unknown, what: string): Json {
  expect(typeof value === 'object' && value !== null && !Array.isArray(value), what)
  return value as Json
}

function oneOf(value: unknown, values: readonly string[]): boolean {
  return typeof value === 'string' && values.includes(value)
}

function expect(ok: boolean, what: string): void {
  if (!ok) throw new ServiceReplyError(`Unexpected ${what} in the service reply`)
}