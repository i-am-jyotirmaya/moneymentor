// Lifted from PR #36 (packages/finance-core/src/client.ts).
import type { AssistantResponse, AuthSession, CategoryCatalog, FinancialAccount, FinancialEventIntent, Transaction, TransactionIntent, TransactionPage, TransactionPatch, UserSettings } from "./models.ts";
import type { Goal, GoalDetail, GoalPlanningRun, GoalPlanVersion, GoalParticipantConsent, CreateGoal, PlanningInput, Commitment, JudgementReportCadence, JudgementReportObservation, JudgementReportScope, HouseholdInvitation, HouseholdRole, HouseholdSummary, SettingsPatch, SaveFinancialAccount, UpdateHouseholdSettingsRequest, HouseholdDashboard, MonthlyDashboardResponse, RegistrationPolicy, SignupInput, SignupInvitation } from "./workspace-models.ts";

export type HttpRequest = { path: string; method: "GET" | "POST" | "PATCH" | "PUT" | "DELETE"; body?: unknown; headers?: Record<string, string> };
export type HttpResponse = { status: number; data: unknown };
export type Transport = (request: HttpRequest) => Promise<HttpResponse>;
export class ApiError extends Error {
  errors: string[];
  status: number;
  outcome: "rejected" | "unknown";
  constructor(message: string, status = 0, outcome: "rejected" | "unknown" = "rejected", errors: string[] = [message]) {
    super(message); this.errors = errors; this.name = "ApiError"; this.status = status; this.outcome = outcome;
  }
}
export class SessionChangedError extends Error {
  constructor() { super("The signed-in session changed. Please try again."); this.name = "SessionChangedError"; }
}
export type PasskeySummary = { id: string; createdAt: string };
type PasskeyOptions = { challengeId: string; publicKey: unknown };
type CredentialPicker = (options: unknown) => Promise<Record<string, unknown> | null>;
export type SessionState = { status: "signedOut" | "loading" | "authenticated" | "unavailable"; session: AuthSession | null };

// Preserve every server error for web AuthForm parity; retain the lifted constructor API.
function errorText(data: unknown): string {
  if (!data || typeof data !== "object") return "The request could not be completed.";
  const body = data as { errors?: unknown; detail?: unknown; title?: unknown; error?: unknown };
  const errors = body.errors;
  if (Array.isArray(errors) && typeof errors[0] === "string") return errors.filter((e): e is string => typeof e === "string").join(" ");
  if (errors && typeof errors === "object") {
    const all = Object.values(errors).flat().filter((e): e is string => typeof e === "string");
    if (all.length) return all.join(" ");
  }
  const text = [body.detail, body.title, body.error].find(v => typeof v === "string");
  return typeof text === "string" ? text : "The request could not be completed.";
}
function serverErrors(data: unknown): string[] {
  const errors = (data as { errors?: unknown } | null)?.errors;
  const all = (Array.isArray(errors) ? errors : errors && typeof errors === "object" ? Object.values(errors).flat() : [])
    .filter((e): e is string => typeof e === "string");
  return all.length ? all : [errorText(data)];
}
function isSession(value: unknown): value is AuthSession {
  const s = value as AuthSession | null;
  return !!s && typeof s.accessToken === "string" && s.accessToken.length > 0
    && typeof s.accessTokenExpiresAt === "string" && Number.isFinite(Date.parse(s.accessTokenExpiresAt))
    && typeof s.user?.id === "string" && s.user.id.length > 0 && typeof s.user?.displayName === "string" && typeof s.requiresPrivacyConsent === "boolean";
}
export function isTransaction(value: unknown): value is Transaction {
  const t = value as Transaction | null;
  return !!t && typeof t.id === "string" && t.id.length > 0 && typeof t.amount === "number"
    && Number.isFinite(t.amount) && t.amount > 0 && typeof t.transactionDate === "string"
    && typeof t.currencyCode === "string" && /^[A-Z]{3}$/.test(t.currencyCode) && ["Expense", "Income", "Transfer", "Investment"].includes(t.type);
}
const isAccount = (a: FinancialAccount | null) => !!a && typeof a.id === 'string' && !!a.id
  && typeof a.householdId === 'string' && typeof a.name === 'string' && typeof a.isActive === 'boolean'
  && typeof a.currencyCode === 'string' && /^[A-Z]{3}$/.test(a.currencyCode)
  && ['BankAccount', 'CreditCard', 'Cash', 'Wallet'].includes(a.accountType)
  && Array.isArray(a.aliases) && a.aliases.every(alias => typeof alias === 'string');
function validSettings(value: UserSettings | null): value is UserSettings {
  if (!value || typeof value.userProfileId !== 'string' || typeof value.displayName !== 'string'
    || typeof value.email !== 'string' || typeof value.currencyCode !== 'string' || !/^[A-Z]{3}$/.test(value.currencyCode)
    || typeof value.timeZone !== 'string' || !['Free', 'Premium'].includes(value.plan)
    || typeof value.requireMerchantForExpenses !== 'boolean' || !['Private', 'Household'].includes(value.defaultTransactionVisibility)) return false;
  try { new Intl.DateTimeFormat('en', { timeZone: value.timeZone }); return true; } catch { return false; }
}

export class FinanceClient {
  private offline = false;
  private deviceLocked = false;

  setDeviceLocked(locked: boolean) { this.deviceLocked = locked; }

  private requireDeviceUnlock() {
    if (this.deviceLocked) throw new ApiError("Unlock Spndrr to continue.");
  }
  private connectionRevision = 0;
  private connectionListeners = new Set<() => void>();
  getOffline = () => this.offline;
  subscribeConnection = (listener: () => void) => { this.connectionListeners.add(listener); return () => { this.connectionListeners.delete(listener); }; };
  private connection(offline: boolean) {
    if (this.offline === offline) return;
    this.offline = offline; this.connectionListeners.forEach(listener => listener());
  }
  private transport: Transport;
  private clearLocalSession: () => Promise<void>;
  private state: SessionState = { status: "signedOut", session: null };
  private listeners = new Set<() => void>();
  private epoch = 0;
  private refreshFlight: Promise<AuthSession> | null = null;
  private authTail: Promise<unknown> = Promise.resolve();

  constructor(transport: Transport, clearLocalSession: () => Promise<void>) {
    this.transport = transport; this.clearLocalSession = clearLocalSession;
  }
  getSnapshot = (): SessionState => this.state;
  subscribe = (listener: () => void): (() => void) => { this.listeners.add(listener); return () => { this.listeners.delete(listener); }; };
  private publish(state: SessionState) { this.state = state; this.listeners.forEach(listener => listener()); }
  private serializeAuth<T>(work: () => Promise<T>): Promise<T> {
    const result = this.authTail.then(work, work);
    this.authTail = result.catch(() => undefined);
    return result;
  }
  private async raw(request: HttpRequest): Promise<unknown> {
    const connectionRevision = this.connectionRevision;
    let response: HttpResponse;
    try { response = await this.transport(request); }
    catch {
      // Optional personalization failures must not disable the log composer.
      if (request.path !== "/api/guidance") { this.connectionRevision++; this.connection(true); }
      throw new ApiError("Could not connect to Spndrr. Please try again in a moment.", 0, request.method === "GET" ? "rejected" : "unknown");
    }
    if (!response || !response.status) {
      if (request.path !== "/api/guidance") { this.connectionRevision++; this.connection(true); }
      throw new ApiError("You're offline. Please try again.", 0, request.method === 'GET' ? 'rejected' : 'unknown');
    }
    if (connectionRevision === this.connectionRevision) this.connection(false);
    if (response.status < 200 || response.status >= 300) {
      throw new ApiError(errorText(response.data), response.status,
        request.method !== "GET" && (response.status >= 500 || response.status === 408) ? "unknown" : "rejected", serverErrors(response.data));
    }
    return response.data;
  }

  login(email: string, password: string): Promise<AuthSession> {
    return this.authenticate('/api/auth/login', { email: email.trim(), password });
  }
  signup(input: SignupInput): Promise<AuthSession> {
    return this.authenticate('/api/auth/users', { ...input, email: input.email.trim() });
  }
  async loginWithPasskey(pickCredential: CredentialPicker): Promise<AuthSession | null> {
    this.requireDeviceUnlock();
    const epoch = this.epoch;
    const options = await this.raw({ path: "/api/auth/passkeys/login/options", method: "POST" }) as PasskeyOptions;
    const credential = await pickCredential(options.publicKey);
    if (!credential) return null;
    if (epoch !== this.epoch) throw new SessionChangedError();
    return this.authenticate("/api/auth/passkeys/login/verify", { challengeId: options.challengeId, credential });
  }
  async registerPasskey(password: string, pickCredential: CredentialPicker): Promise<boolean> {
    this.requireDeviceUnlock();
    const epoch = this.epoch;
    const expiresAt = this.state.session?.accessTokenExpiresAt;
    if (expiresAt && Date.parse(expiresAt) <= Date.now() + 5 * 60_000) await this.refresh();
    if (epoch !== this.epoch) throw new SessionChangedError();
    const options = await this.request<PasskeyOptions>("/api/auth/passkeys/registration/options", "POST", { password });
    const session = this.state.session;
    if (!session || epoch !== this.epoch) throw new SessionChangedError();
    const credential = await pickCredential(options.publicKey);
    if (!credential) return false;
    if (epoch !== this.epoch) throw new SessionChangedError();
    // The OS picker can background the app. Finish the already-started ceremony with its original session.
    await this.raw({ path: "/api/auth/passkeys/registration/verify", method: "POST",
      body: { challengeId: options.challengeId, credential }, headers: { Authorization: `Bearer ${session.accessToken}` } });
    return true;
  }
  listPasskeys() { return this.request<PasskeySummary[]>("/api/auth/passkeys"); }
  removePasskey(id: string, password: string) {
    return this.request<void>(`/api/auth/passkeys/${encodeURIComponent(id)}/remove`, "POST", { password });
  }
  async registration(): Promise<RegistrationPolicy> {
    const value = await this.raw({ path: '/api/auth/registration', method: 'GET' }) as RegistrationPolicy | null;
    if (!value || !['Open', 'RequestOnly'].includes(value.mode)) throw new ApiError('Registration availability could not be verified. Try again.');
    return value;
  }
  validateInvitation(token: string) { return this.raw({ path: '/api/auth/signup-invitations/validate', method: 'POST', body: { token } }) as Promise<SignupInvitation>; }
  requestAccess(input: { name: string; email: string; reason?: string }) {
    return this.raw({ path: '/api/auth/access-requests', method: 'POST', body: input });
  }
  async privacyPolicy(): Promise<{ version: string; effectiveDate: string; policyUrl: string; supportEmail: string }> {
    const value = await this.raw({ path: '/api/public/privacy', method: 'GET' }) as { version: string; effectiveDate: string; policyUrl: string; supportEmail: string } | null;
    if (!value || typeof value.version !== 'string' || !value.version.trim() || typeof value.effectiveDate !== 'string'
      || typeof value.policyUrl !== 'string' || !value.policyUrl.startsWith('https://') || typeof value.supportEmail !== 'string') {
      throw new ApiError('The current privacy policy could not be verified. Try again before accepting.');
    }
    return value;
  }
  private async authenticate(path: string, body: unknown): Promise<AuthSession> {
    this.requireDeviceUnlock();
    const epoch = ++this.epoch;
    this.publish({ status: "loading", session: null });
    return this.serializeAuth(async () => {
      try {
        // A different sign-in must not inherit the previous user's refresh cookie.
        await this.clearLocalSession();
        const session = await this.raw({ path, method: "POST", body });
        if (epoch !== this.epoch) throw new SessionChangedError();
        if (!isSession(session)) throw new ApiError("The server returned an invalid sign-in response.");
        this.publish({ status: "authenticated", session });
        return session;
      } catch (error) {
        if (epoch === this.epoch) this.publish({ status: "signedOut", session: null });
        throw error;
      }
    });
  }
  async restore(): Promise<void> {
    this.requireDeviceUnlock();
    this.publish({ status: "loading", session: null });
    try { await this.refresh(); }
    catch (error) {
      if (error instanceof SessionChangedError) return;
      if (this.state.status !== "signedOut") this.publish({ status: "unavailable", session: null });
      throw error;
    }
  }
  async refresh(): Promise<AuthSession> {
    this.requireDeviceUnlock();
    if (this.refreshFlight) return this.refreshFlight;
    const epoch = this.epoch;
    const flight = this.serializeAuth(async () => {
      try {
        this.requireDeviceUnlock();
        const session = await this.raw({ path: "/api/auth/refresh", method: "POST" });
        if (epoch !== this.epoch) throw new SessionChangedError();
        if (!isSession(session)) throw new ApiError("The server returned an invalid session response.");
        this.publish({ status: "authenticated", session });
        return session;
      } catch (error) {
        if (epoch === this.epoch && error instanceof ApiError && error.status === 401) {
          await this.clearLocalSession();
          ++this.epoch;
          this.publish({ status: "signedOut", session: null });
        }
        throw error;
      }
    });
    this.refreshFlight = flight;
    void flight.finally(() => { if (this.refreshFlight === flight) this.refreshFlight = null; }).catch(() => undefined);
    return flight;
  }
  async logout(): Promise<void> {
    ++this.epoch;
    this.publish({ status: "signedOut", session: null });
    await this.serializeAuth(async () => {
      try { await this.raw({ path: "/api/auth/logout", method: "POST" }); }
      finally { await this.clearLocalSession(); }
    });
  }
  async request<T>(path: string, method: HttpRequest["method"] = "GET", body?: unknown, headers?: Record<string, string>): Promise<T> {
    this.requireDeviceUnlock();
    if (!path.startsWith("/api/") || path.includes("://") || path.includes("..")) throw new ApiError("Invalid API path.");
    if (this.offline && method !== 'GET') throw new ApiError("You're offline. Reconnect before making changes.", 0);
    const epoch = this.epoch;
    let session = this.state.session;
    if (!session) throw new ApiError("Please sign in again.", 401);
    if (Date.parse(session.accessTokenExpiresAt) <= Date.now() + 30000) session = await this.refresh();
    if (epoch !== this.epoch) throw new SessionChangedError();
    const send = (token: string) => {
      this.requireDeviceUnlock();
      return this.raw({ path, method, body, headers: { ...headers, Authorization: `Bearer ${token}` } });
    };
    let result: unknown;
    try { result = await send(session.accessToken); }
    catch (error) {
      if (!(error instanceof ApiError) || error.status !== 401 || epoch !== this.epoch) throw error;
      const current = this.state.session;
      const renewed = current && current.accessToken !== session.accessToken ? current : await this.refresh();
      if (epoch !== this.epoch) throw new SessionChangedError();
      result = await send(renewed.accessToken);
    }
    if (epoch !== this.epoch) {
      if (method !== 'GET') throw new ApiError('The session changed while saving. Check the transaction before starting another.', 0, 'unknown');
      throw new SessionChangedError();
    }
    return result as T;
  }
  monthlyDashboard(input: { month?: string; householdId?: string } = {}): Promise<MonthlyDashboardResponse> {
    const params = new URLSearchParams();
    if (input.month) params.set("month", input.month);
    if (input.householdId) params.set("householdId", input.householdId);
    const query = params.toString();
    return this.request(`/api/dashboard/monthly${query ? `?${query}` : ""}`);
  }
  listActiveJudgements(input: { householdId: string; scope: JudgementReportScope; cadence?: JudgementReportCadence }): Promise<JudgementReportObservation[]> {
    const params = new URLSearchParams({ householdId: input.householdId, scope: input.scope });
    if (input.cadence) params.set('cadence', input.cadence);
    return this.request(`/api/judgements/active?${params}`);
  }
  dismissJudgement(id: string): Promise<void> {
    return this.request(`/api/judgements/${encodeURIComponent(id)}/dismiss`, 'POST');
  }
  explainJudgement(id: string, text: string): Promise<{ feedbackId: string }> {
    return this.request(`/api/judgements/${encodeURIComponent(id)}/explanations`, 'POST', { text, shareWithHousehold: false });
  }
  households(): Promise<HouseholdDashboard> {
    return this.request("/api/households");
  }
  async categories(householdId?: string): Promise<CategoryCatalog> {
    const value = await this.request<CategoryCatalog>(`/api/categories${householdId ? `?householdId=${encodeURIComponent(householdId)}` : ''}`);
    if (!value || typeof value.householdId !== 'string' || (householdId && value.householdId !== householdId)
      || typeof value.canWrite !== 'boolean' || !Array.isArray(value.categories) || !value.categories.every(c => c && typeof c.id === 'string'
        && typeof c.name === 'string' && ['Expense', 'Income'].includes(c.type) && typeof c.isHidden === 'boolean'
        && (c.parentCategoryId === null || typeof c.parentCategoryId === 'string') && Number.isFinite(c.sortOrder))) {
      throw new ApiError('Your category data could not be verified. Refresh before entering a transaction.');
    }
    return value;
  }
  async accounts(householdId?: string): Promise<FinancialAccount[]> {
    const value = await this.request<FinancialAccount[]>(`/api/financial-accounts${householdId ? `?householdId=${encodeURIComponent(householdId)}` : ''}`);
    if (!Array.isArray(value) || !value.every(a => isAccount(a) && (!householdId || a.householdId === householdId))) {
      throw new ApiError('Your account data could not be verified. Refresh before entering a transaction.');
    }
    return value;
  }
  async settings(): Promise<UserSettings> {
    const value = await this.request<UserSettings>('/api/settings/me');
    if (!validSettings(value)) throw new ApiError('Your currency and time-zone settings could not be verified. Refresh before entering a transaction.');
    return value;
  }
  async transactions(month: string, page = 1, householdId?: string): Promise<TransactionPage> {
    if (!/^\d{4}-(0[1-9]|1[0-2])$/.test(month) || !Number.isSafeInteger(page) || page < 1) throw new ApiError('Choose a valid transaction month and page.');
    const value = await this.request<TransactionPage>(`/api/transactions?month=${encodeURIComponent(month)}&page=${page}&pageSize=30${householdId ? `&householdId=${encodeURIComponent(householdId)}` : ''}`);
    if (!value || value.month !== month || value.page !== page
      || (value.firstTransactionMonth != null && !/^\d{4}-(0[1-9]|1[0-2])$/.test(value.firstTransactionMonth))
      || !Number.isSafeInteger(value.pageSize) || value.pageSize < 1
      || !Number.isSafeInteger(value.totalCount) || value.totalCount < 0 || !Number.isSafeInteger(value.totalPages) || value.totalPages < 0
      || !Array.isArray(value.items) || value.items.length > value.pageSize || !value.items.every(t => isTransaction(t) && (!householdId || t.householdId === householdId))) {
      throw new ApiError('Your transaction history could not be verified. Refresh to load the saved records.');
    }
    return value;
  }
  async listDeletedTransactions(householdId?: string): Promise<{ items: Transaction[] }> {
    const value = await this.request<{ items: Transaction[] }>(`/api/transactions/trash${householdId ? `?householdId=${encodeURIComponent(householdId)}` : ''}`);
    if (!value || !Array.isArray(value.items) || !value.items.every(t => isTransaction(t) && (!householdId || t.householdId === householdId))) {
      throw new ApiError('Your deleted transactions could not be verified. Refresh to load the saved records.');
    }
    return value;
  }
  async deleteTransaction(id: string): Promise<Transaction> {
    const value = await this.request<unknown>(`/api/transactions/${encodeURIComponent(id)}`, 'DELETE');
    if (!isTransaction(value) || value.id !== id) throw new ApiError('The delete response could not be verified. Check Recently deleted.', 0, 'unknown');
    return value;
  }
  async restoreTransaction(id: string): Promise<Transaction> {
    const value = await this.request<unknown>(`/api/transactions/${encodeURIComponent(id)}/restore`, 'POST');
    if (!isTransaction(value) || value.id !== id) throw new ApiError('The restore response could not be verified. Check the saved transaction.', 0, 'unknown');
    return value;
  }
  async createTransaction(intent: Readonly<TransactionIntent>): Promise<Transaction> {
    const value = await this.request<unknown>("/api/transactions", "POST", intent);
    if (!isTransaction(value) || value.amount !== intent.amount || value.kind !== intent.eventKind
      || value.accountId !== intent.accountId || value.categoryId !== intent.categoryId || value.householdId !== intent.householdId
      || value.transactionDate.slice(0, 10) !== intent.date) throw new ApiError("The save response could not be verified. Retry the same transaction reference.", 0, "unknown");
    return value;
  }
  async updateTransaction(id: string, patch: TransactionPatch): Promise<Transaction> {
    const value = await this.request<unknown>(`/api/transactions/${encodeURIComponent(id)}`, "PATCH", patch);
    if (!isTransaction(value) || value.id !== id) throw new ApiError("The update response could not be verified. Check the saved transaction.", 0, "unknown");
    return value;
  }
  async createFinancialEvent(intent: Readonly<FinancialEventIntent>): Promise<Transaction> {
    const value = await this.request<unknown>('/api/transactions', 'POST', intent);
    if (!isTransaction(value) || value.amount !== intent.amount || value.kind !== intent.eventKind
      || value.accountId !== intent.accountId || value.householdId !== intent.householdId
      || (value.counterpartyAccountId ?? null) !== (intent.counterpartyAccountId ?? null)
      || (intent.categoryId && value.categoryId !== intent.categoryId)
      || value.transactionDate.slice(0, 10) !== intent.date) throw new ApiError('The financial event response could not be verified. Check the saved event before another change.', 0, 'unknown');
    return value;
  }
  async sendAssistant(input: { text: string; inputMode: 'Text' | 'Voice'; householdId?: string; transactionDate?: string; currencyCode?: string; locale?: string; financeContextId?: string }): Promise<AssistantResponse> {
    if (!input.text.trim() || input.text.length > 4000) throw new ApiError("Enter a message of up to 4000 characters.");
    const value = await this.request<AssistantResponse>("/api/assistant/messages", "POST", input);
    if (!value || !["Responded", "NeedsClarification", "Unsupported", "Failed"].includes(value.status)
      || (value.assistantMessage !== null && typeof value.assistantMessage !== 'string')
      || !Array.isArray(value.errors) || !value.errors.every(error => typeof error === 'string')
      || (value.transaction !== null && !isTransaction(value.transaction))
      || (value.transactions !== undefined && (!Array.isArray(value.transactions) || !value.transactions.every(isTransaction)))) {
      throw new ApiError("The assistant response could not be verified. Check recent transactions before sending again.", 0, "unknown");
    }
    return value;
  }
  async createTranscriptionSession(): Promise<{ token: string; version: string }> {
    const session = await this.request<{ token: string; version: string }>(
      '/api/assistant/transcription-session', 'POST',
    );
    if (!session?.token || !session.version) throw new ApiError('Could not start live transcription.');
    return session;
  }
  async createAccount(name: string, accountType: FinancialAccount["accountType"]) {
    const account = await this.request<FinancialAccount>("/api/financial-accounts", "POST", {
      householdId: null, name: name.trim(), accountType, institution: null, last4: null,
      aliases: [], shared: false, isActive: true,
    });
    if (!account || typeof account.id !== 'string' || !account.id || typeof account.householdId !== 'string'
      || typeof account.name !== 'string' || !['BankAccount', 'CreditCard', 'Cash', 'Wallet'].includes(account.accountType)
      || typeof account.currencyCode !== 'string' || typeof account.isActive !== 'boolean') {
      throw new ApiError('The account response could not be verified. Check the account list before creating another.', 0, 'unknown');
    }
    return account;
  }
  createHousehold(name: string): Promise<HouseholdSummary> {
    return this.request('/api/households', 'POST', { name });
  }
  householdInvitations(): Promise<HouseholdInvitation[]> {
    return this.request('/api/households/invitations');
  }
  sentHouseholdInvitations(id: string): Promise<HouseholdInvitation[]> {
    return this.request(`/api/households/${encodeURIComponent(id)}/invitations`);
  }
  createHouseholdInvitation(id: string, input: { email: string; role: HouseholdRole }): Promise<HouseholdInvitation> {
    return this.request(`/api/households/${encodeURIComponent(id)}/invitations`, 'POST', input);
  }
  respondToHouseholdInvitation(id: string, response: 'accept' | 'decline'): Promise<HouseholdInvitation> {
    return this.request(`/api/households/invitations/${encodeURIComponent(id)}/${response}`, 'POST');
  }
  updateHouseholdSettings(id: string, input: UpdateHouseholdSettingsRequest): Promise<HouseholdSummary> {
    return this.request(`/api/households/${encodeURIComponent(id)}/settings`, 'PATCH', input);
  }
  async updateSettings(input: SettingsPatch): Promise<UserSettings> {
    // Only editable preferences belong on the wire; plan is server-controlled.
    const { currencyCode, timeZone, requireMerchantForExpenses, defaultTransactionVisibility } = input;
    const value = await this.request<UserSettings>('/api/settings/me', 'PATCH', { currencyCode, timeZone, requireMerchantForExpenses, defaultTransactionVisibility });
    if (!validSettings(value)) throw new ApiError('The settings response could not be verified. Refresh your settings.', 0, 'unknown');
    return value;
  }
  async exportPrivacy(): Promise<Record<string, unknown>> {
    const value = await this.request<unknown>('/api/privacy/export');
    if (!value || typeof value !== 'object' || Array.isArray(value)) throw new ApiError('Could not verify your privacy export. Try again.');
    return value as Record<string, unknown>;
  }
  async deleteAccount(input: { password: string; confirmation: string }): Promise<void> {
    await this.request('/api/privacy/account', 'DELETE', input);
    ++this.epoch;
    this.publish({ status: 'signedOut', session: null });
    await this.clearLocalSession();
  }
  async saveFinancialAccount(input: SaveFinancialAccount, id?: string): Promise<FinancialAccount> {
    const value = await this.request<FinancialAccount>(`/api/financial-accounts${id ? `/${encodeURIComponent(id)}` : ''}`, id ? 'PUT' : 'POST', input);
    if (!isAccount(value)) throw new ApiError('The account response could not be verified. Check the account list before saving again.', 0, 'unknown');
    return value;
  }
  listGoals(householdId: string): Promise<Goal[]> { return this.request(`/api/goals?householdId=${encodeURIComponent(householdId)}`); }
  listCommitments(householdId: string): Promise<Commitment[]> { return this.request(`/api/commitments?householdId=${encodeURIComponent(householdId)}`); }
  createGoal(input: CreateGoal): Promise<Goal> { return this.request('/api/goals', 'POST', input); }
  getGoal(id: string): Promise<GoalDetail> { return this.request(`/api/goals/${encodeURIComponent(id)}`); }
  createGoalPlanningRun(id: string, input: PlanningInput, key: string): Promise<GoalPlanningRun> { return this.request(`/api/goals/${encodeURIComponent(id)}/planning-runs`, 'POST', input, { 'Idempotency-Key': key }); }
  getGoalPlanningRun(id: string, runId: string): Promise<GoalPlanningRun> { return this.request(`/api/goals/${encodeURIComponent(id)}/planning-runs/${encodeURIComponent(runId)}`); }
  activateGoalPlan(id: string, versionId: string, key: string): Promise<GoalPlanVersion> { return this.request(`/api/goals/${encodeURIComponent(id)}/plans/${encodeURIComponent(versionId)}/activate`, 'POST', undefined, { 'Idempotency-Key': key }); }
  customizeGoalPlan(id: string, versionId: string, input: PlanningInput & { context?: string }): Promise<GoalPlanVersion> { return this.request(`/api/goals/${encodeURIComponent(id)}/plans/${encodeURIComponent(versionId)}/customizations`, 'POST', input); }
  reviewGoalPlan(id: string, versionId: string, key: string): Promise<GoalPlanningRun> { return this.request(`/api/goals/${encodeURIComponent(id)}/plans/${encodeURIComponent(versionId)}/review-runs`, 'POST', { locale: 'en-IN' }, { 'Idempotency-Key': key }); }
  putGoalParticipantConsent(id: string): Promise<GoalParticipantConsent> { return this.request(`/api/goals/${encodeURIComponent(id)}/participant-consent`, 'PUT'); }
  deleteGoalParticipantConsent(id: string): Promise<void> { return this.request(`/api/goals/${encodeURIComponent(id)}/participant-consent`, 'DELETE'); }
  acceptPrivacy(policyVersion: string) {
    return this.request("/api/privacy/consents", "POST", { policyVersion, accepted: true });
  }
}
