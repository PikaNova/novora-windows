export type ControlCenterAction =
  | 'refresh'
  | 'start'
  | 'restart'
  | 'stop'
  | 'openWeb'
  | 'copyLocal'
  | 'copyLan'
  | 'copyDiagnosis'
  | 'exportDiagnosis'
  | 'logs'
  | 'setup'
  | 'settings';

export type ControlCenterPage = 'overview' | 'setup' | 'settings' | 'updates' | 'logs' | 'backups' | 'about';

export type PageAction =
  | 'navigate'
  | 'setupInspect' | 'setupBack' | 'setupNext' | 'setupApply' | 'setupCredential'
  | 'settingsApply' | 'settingsReset'
  | 'updateCheck' | 'updateDownload' | 'updateInstall' | 'updateLater' | 'updateSetup' | 'updateCancel'
  | 'updateImport' | 'updateHistory' | 'updateClearCache' | 'updateTelemetry'
  | 'componentUpdateUi'
  | 'logRefresh' | 'logExport' | 'logDiagnosticsBundle' | 'logOpenFolder' | 'logOptions'
  | 'backupCreate' | 'backupValidate' | 'backupRestore' | 'backupDelete' | 'backupOpenFolder' | 'backupSelect'
  | 'aboutCopy';

export interface ControlCenterState {
  activePage?: ControlCenterPage;
  service: string;
  database: string;
  health: string;
  lanState: string;
  lanAddresses: string[];
  port: number;
  checkedAt: string;
  healthDetail: string;
  version: string;
  overallState: string;
  diagnosis: string;
  processText: string;
  canStart: boolean;
  canRestart: boolean;
  canStop: boolean;
  canOpenWeb: boolean;
  busy: boolean;
  dark: boolean;
  message?: string;
  operation?: { item?: string; detail?: string; progress?: number; failed?: boolean };
  task?: { item: string; detail: string; progress: number | null; elapsedSeconds: number; timeoutSeconds?: number | null } | null;
  setup?: SetupState;
  settings?: SettingsState;
  updates?: UpdatesState;
  logs?: LogsState;
  backups?: BackupsState;
  about?: AboutState;
}

export interface SetupState {
  step?: number;
  summary?: string;
  count?: string;
  inspecting?: boolean;
  passed?: boolean;
  items?: { title: string; detail: string; status: string; blocking?: boolean }[];
  options?: Record<string, boolean | null>;
  port?: number;
  retention?: number;
  applyResult?: string;
  credential?: string;
}

export interface SettingsState {
  port?: number;
  retention?: number;
  values?: Record<string, boolean | null>;
  applyResult?: string;
}

export interface UpdatesState {
  currentVersion?: string;
  channel?: string;
  channelStatus?: string;
  trustHint?: string;
  resultTitle?: string;
  resultHint?: string;
  releaseNotes?: string;
  progress?: number;
  progressText?: string;
  progressIndeterminate?: boolean;
  busy?: boolean;
  operation?: {
    item?: string;
    phase?: string;
    progress?: number;
    progressIndeterminate?: boolean;
    canCancel?: boolean;
  };
  canCancel?: boolean;
  canCheck?: boolean;
  canDownload?: boolean;
  canInstall?: boolean;
  canLater?: boolean;
  canSetup?: boolean;
  canImport?: boolean;
  history?: { heading: string; metadata: string; detail: string }[];
  telemetryOptIn?: boolean;
  telemetryStatus?: string;
}

export interface LogsState {
  source?: string;
  level?: string;
  search?: string;
  paused?: boolean;
  autoScroll?: boolean;
  lines?: { text: string; level?: string }[];
  empty?: boolean;
  hits?: string;
  notice?: string;
}

export interface BackupsState {
  files?: { name: string; size: string; modified: string; kind: string }[];
  selected?: string;
  result?: string;
  canValidate?: boolean;
  canRestore?: boolean;
  canDelete?: boolean;
}

export interface AboutState {
  status?: string;
  productVersion?: string;
  activeVersion?: string;
  build?: string;
  buildTime?: string;
  windows?: string;
  windowsBuild?: string;
  architecture?: string;
  dotnet?: string;
  powerShell?: string;
  node?: string;
  postgres?: string;
  installRoot?: string;
  dataRoot?: string;
}

export type HostMessage =
  | { type: 'state'; state: ControlCenterState }
  | { type: 'error'; message: string };

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (message: unknown) => void;
        addEventListener: (type: 'message', listener: (event: MessageEvent<HostMessage>) => void) => void;
        removeEventListener: (type: 'message', listener: (event: MessageEvent<HostMessage>) => void) => void;
      };
    };
  }
}

export const webview = window.chrome?.webview;
export const isEmbedded = Boolean(webview);

export function sendAction(action: ControlCenterAction | PageAction, payload?: Record<string, unknown>) {
  webview?.postMessage({ type: 'action', action, ...payload });
}
