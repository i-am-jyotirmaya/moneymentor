"use client";
import type {
  CategoryCatalogResponse,
  Commitment,
  FinanceQuestionAnswer,
  Goal,
  MonthlyDashboardResponse,
  TransactionListItem,
  UpdateUserSettingsRequest,
  UserSettingsResponse,
} from "@/lib/api";
import {
  ApiError,
  acceptPrivacyConsent,
  createHousehold,
  createHouseholdInvitation,
  deleteAccount,
  deleteTransaction,
  downloadPrivacyExport,
  getMonthlyDashboard,
  getUserSettings,
  listCategories,
  listCommitments,
  listDeletedTransactions,
  listGoals,
  listHouseholdInvitations,
  listHouseholds,
  listSentHouseholdInvitations,
  listTransactions,
  logout,
  refreshSession,
  respondToHouseholdInvitation,
  restoreTransaction,
  submitAssistantMessage as sendAssistantMessage,
  transcribeAssistantAudio,
  updateHouseholdSettings,
  updateTransaction,
  updateUserSettings,
} from "@/lib/api";
import {
  clearAuthSession,
  getAuthSessionSnapshot,
  isAccessTokenExpired,
  saveAuthSession,
  subscribeToAuthSession,
} from "@/lib/auth-session";
import { saveExport } from "@/lib/platform";
import {
  FormEvent,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import { useProgressRouter as useRouter } from "../_components/navigation-progress";
import { transactionPageSize } from "../_components/workspace-config";
import {
  getCurrentMonthKey,
  getFallbackAssistantMessage,
  looksLikeFinanceQuestion,
  toSettingsForm,
  toTransactionEditForm,
} from "../_components/workspace-format";
import {
  AppSection,
  InputMode,
  Message,
  SettingsForm,
} from "../_components/workspace-types";
import { useHouseholdScopeState } from "./use-household-scope-state";
import { usePrivacyState } from "./use-privacy-state";
import { useTransactionState } from "./use-transaction-state";
import {
  useDesktopViewport,
  useUrlHash,
  useWorkspaceUrl,
  validMonth,
  validPage,
} from "./use-workspace-url";

export function useWorkspaceController() {
  const router = useRouter();
  const session = useSyncExternalStore(
    subscribeToAuthSession,
    getAuthSessionSnapshot,
    () => null,
  );
  const { pathname, params, updateQuery } = useWorkspaceUrl();
  const isDesktop = useDesktopViewport();
  const hash = useUrlHash();
  const activeSection = (
    pathname === "/" ? "home" : pathname.replace(/^\/|\/$/g, "")
  ) as AppSection;
  const visibleSection =
    activeSection === "home"
      ? isDesktop
        ? "dashboard"
        : "assistant"
      : activeSection;
  const requestedMonth = validMonth(params.get("month"));
  const requestedPage = validPage(params.get("page"));
  const requestedHousehold = params.get("household");
  const editId = params.get("edit");
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);
  const desktopAssistantOpen = hash === "#assistant";
  const [text, setText] = useState("");
  const [inputMode, setInputMode] = useState<InputMode>("Text");
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [isListening, setIsListening] = useState(false);
  const [messages, setMessages] = useState<Message[]>([
    {
      id: "seed-assistant",
      role: "assistant",
      text: "Tell me what you spent or received, or ask where your money went this month.",
    },
  ]);
  const {
    transactions,
    setTransactions,
    transactionPage,
    setTransactionPage,
    transactionMonth,
    setTransactionMonth,

    editForm,
    setEditForm,
    deletedTransactions,
    setDeletedTransactions,
    undoTransaction,
    setUndoTransaction,
    isLoadingTransactions,
    isSavingTransaction,
    setIsSavingTransaction,
  } = useTransactionState(getCurrentMonthKey());
  const [dashboardMonth, setDashboardMonth] = useState(getCurrentMonthKey);
  const [settings, setSettings] = useState<UserSettingsResponse | null>(null);
  const [settingsForm, setSettingsForm] = useState<SettingsForm | null>(null);
  const {
    households,
    setHouseholds,
    householdInvitations,
    setHouseholdInvitations,
    sentHouseholdInvitations,
    setSentHouseholdInvitations,
    householdNotice,
    setHouseholdNotice,
    selectedHouseholdId,
    setSelectedHouseholdId: storeSelectedHouseholdId,
    householdName,
    setHouseholdName,
    memberEmail,
    setMemberEmail,
    memberRole,
    setMemberRole,
    isSavingHousehold,
    setIsSavingHousehold,
  } = useHouseholdScopeState();
  const [dashboard, setDashboard] = useState<MonthlyDashboardResponse | null>(
    null,
  );
  const [categoryCatalog, setCategoryCatalog] =
    useState<CategoryCatalogResponse | null>(null);
  const [goals, setGoals] = useState<Goal[]>([]);
  const [commitments, setCommitments] = useState<Commitment[]>([]);
  const [sessionReady, setSessionReady] = useState(false);
  const {
    isAcceptingConsent,
    setIsAcceptingConsent,
    deletionPassword,
    setDeletionPassword,
    deletionConfirmation,
    setDeletionConfirmation,
    isPrivacyWorking,
    setIsPrivacyWorking,
  } = usePrivacyState();
  const [isLoadingData, setIsLoadingData] = useState(true);
  const isLoadingDashboard = isLoadingData;
  const [isSavingSettings, setIsSavingSettings] = useState(false);
  const [error, setError] = useState<string | null>(null);
  type AudioRecording = { recorder?: MediaRecorder; stream?: MediaStream; timer?: number };
  const recordingRef = useRef<AudioRecording | null>(null);
  const voiceGeneration = useRef(0);
  const chatEndRef = useRef<HTMLDivElement | null>(null);

  const releaseRecording = useCallback(() => {
    const recording = recordingRef.current;
    recordingRef.current = null;
    if (!recording) return;
    window.clearTimeout(recording.timer);
    if (recording.recorder?.state === "recording") recording.recorder.stop();
    recording.stream?.getTracks().forEach(track => track.stop());
    setIsListening(false);
  }, []);

  const setSelectedHouseholdId = useCallback(
    (id: string | null) => {
      updateQuery({ household: id, page: null, edit: null });
    },
    [updateQuery],
  );
  const desktopSection = activeSection === "home" ? "dashboard" : activeSection;
  const mobileSection = activeSection === "home" ? "assistant" : activeSection;
  const selectedTransaction = useMemo(
    () => transactions.find((transaction) => transaction.id === editId) ?? null,
    [editId, transactions],
  );
  const income = dashboard?.income ?? 0;
  const spends = dashboard?.spends ?? 0;
  const saved = dashboard?.saved ?? income - spends;
  const currencyCode =
    settings?.currencyCode ?? dashboard?.currencyCode ?? "INR";
  const selectedHousehold = households?.households.find(
    (household) => household.id === selectedHouseholdId,
  );
  const canWriteSelectedHousehold = selectedHousehold?.canWrite ?? true;
  const greetingName = useMemo(() => {
    const name = session?.user.displayName?.trim();
    return name ? name.split(/\s+/)[0] : "there";
  }, [session]);

  const handleApiError = useCallback(
    (caughtError: unknown, fallbackMessage: string) => {
      if (caughtError instanceof ApiError) {
        if (caughtError.status === 401) {
          clearAuthSession();
          router.push("/login");
          return;
        }

        setError(caughtError.errors.join(" "));
        return;
      }

      setError(fallbackMessage);
    },
    [router],
  );

  const refreshAppData = useCallback(
    async (accessToken: string, isCurrentRequest: () => boolean) => {
      setIsLoadingData(true);
      setError(null);

      try {
        const [settingsResult, householdResult, invitationResult] =
          await Promise.all([
            getUserSettings(accessToken),
            listHouseholds(accessToken),
            listHouseholdInvitations(accessToken),
          ]);
        const effectiveHouseholdId = householdResult.households.some(
          (household) => household.id === requestedHousehold,
        )
          ? requestedHousehold!
          : householdResult.defaultHouseholdId;
        const effectiveHousehold = householdResult.households.find(
          (household) => household.id === effectiveHouseholdId,
        );
        const [
          transactionResult,
          dashboardResult,
          trashResult,
          sentInvitationResult,
          categoryResult,
          goalResult,
          commitmentResult,
        ] = await Promise.all([
          listTransactions(accessToken, {
            page: requestedPage,
            month: requestedMonth,
            pageSize: transactionPageSize,
            householdId: effectiveHouseholdId,
          }),
          getMonthlyDashboard(accessToken, {
            householdId: effectiveHouseholdId,
            month: requestedMonth,
          }),
          listDeletedTransactions(accessToken, effectiveHouseholdId),
          effectiveHousehold?.kind === "Family" &&
          (effectiveHousehold.role === "Owner" ||
            effectiveHousehold.role === "Admin")
            ? listSentHouseholdInvitations(accessToken, effectiveHouseholdId)
            : Promise.resolve([]),
          listCategories(accessToken, effectiveHouseholdId),
          listGoals(accessToken, effectiveHouseholdId),
          listCommitments(accessToken, effectiveHouseholdId),
        ]);

        if (!isCurrentRequest()) {
          return;
        }

        setSettings(settingsResult);
        setSettingsForm(toSettingsForm(settingsResult));
        setTransactions(transactionResult.items);
        setTransactionPage(transactionResult);
        setTransactionMonth(transactionResult.month);
        setHouseholds(householdResult);
        setHouseholdInvitations(invitationResult);
        setSentHouseholdInvitations(sentInvitationResult);
        setDeletedTransactions(trashResult.items);
        setDashboard(dashboardResult);
        setCategoryCatalog(categoryResult);
        setGoals(goalResult);
        setCommitments(commitmentResult);
        setDashboardMonth(dashboardResult.month);
        storeSelectedHouseholdId(effectiveHouseholdId);
      } catch (caughtError) {
        if (isCurrentRequest()) {
          handleApiError(caughtError, "Could not load your Spndrr workspace.");
        }
      } finally {
        if (isCurrentRequest()) {
          setIsLoadingData(false);
        }
      }
    },
    [
      handleApiError,
      requestedHousehold,
      requestedMonth,
      requestedPage,
      setDeletedTransactions,
      setHouseholdInvitations,
      setHouseholds,
      storeSelectedHouseholdId,
      setSentHouseholdInvitations,
      setTransactionMonth,
      setTransactionPage,
      setTransactions,
    ],
  );

  useEffect(() => {
    const existingSession = getAuthSessionSnapshot();
    if (existingSession && !isAccessTokenExpired(existingSession)) {
      const timeoutId = window.setTimeout(() => setSessionReady(true), 0);
      return () => window.clearTimeout(timeoutId);
    }

    let active = true;
    let retryTimer: number | undefined;
    let attempts = 0;
    async function restoreSession() {
      try {
        await refreshSession();
        if (active) {
          setError(null);
          setSessionReady(true);
        }
      } catch (caughtError) {
        if (!active) return;
        if (caughtError instanceof ApiError && caughtError.status === 401) {
          setSessionReady(true);
          return;
        }
        setError("Could not reach Spndrr. Reconnecting automatically…");
        retryTimer = window.setTimeout(
          () => void restoreSession(),
          Math.min(1000 * 2 ** attempts++, 10000),
        );
      }
    }
    void restoreSession();
    return () => {
      active = false;
      window.clearTimeout(retryTimer);
    };
  }, []);

  useEffect(() => {
    chatEndRef.current?.scrollIntoView({ behavior: "smooth", block: "end" });
  }, [messages, isSubmitting]);

  useEffect(() => {
    let active = true;
    if (!sessionReady || !session || session.requiresPrivacyConsent) {
      return;
    }

    const timeoutId = window.setTimeout(() => {
      void refreshAppData(session.accessToken, () => active);
    }, 0);

    return () => {
      active = false;
      window.clearTimeout(timeoutId);
    };
  }, [refreshAppData, session, sessionReady]);

  useEffect(() => {
    const generation = ++voiceGeneration.current;
    return () => {
      voiceGeneration.current = generation + 1;
      releaseRecording();
    };
  }, [releaseRecording, session?.accessToken, selectedHouseholdId]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      setEditForm(
        selectedTransaction ? toTransactionEditForm(selectedTransaction) : null,
      );
    }, 0);
    return () => window.clearTimeout(timer);
  }, [selectedTransaction, setEditForm]);

  async function signOut() {
    try {
      await logout(session?.accessToken);
    } finally {
      router.push("/login");
    }
  }

  function appendMessage(role: Message["role"], messageText: string,
    financeAnswer?: FinanceQuestionAnswer, contextHouseholdId?: string | null) {
    setMessages((current) => [
      ...current,
      {
        id: `${role}-${Date.now()}-${Math.random().toString(36).slice(2)}`,
        role,
        text: messageText,
        ...(financeAnswer ? { financeAnswer, contextHouseholdId } : {}),
      },
    ]);
  }

  function selectTransaction(transaction: TransactionListItem) {
    updateQuery({ edit: transaction.id });
    setEditForm(toTransactionEditForm(transaction));
  }

  function closeTransactionEditor() {
    updateQuery({ edit: null });
    setEditForm(null);
  }

  async function startVoiceInput() {
    if (isSubmitting || !session || recordingRef.current) return;
    setError(null);
    const recording: AudioRecording = {};
    const generation = voiceGeneration.current;
    recordingRef.current = recording;
    setIsListening(true);
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      if (recordingRef.current !== recording) { stream.getTracks().forEach(track => track.stop()); return; }
      recording.stream = stream;
      const mimeType = ["audio/webm;codecs=opus", "audio/mp4", "audio/ogg;codecs=opus"].find(type => MediaRecorder.isTypeSupported(type));
      const recorder = new MediaRecorder(stream, mimeType ? { mimeType } : undefined);
      recording.recorder = recorder;
      const chunks: Blob[] = [];
      recorder.ondataavailable = event => { if (event.data.size) chunks.push(event.data); };
      recorder.onerror = () => { releaseRecording(); setError("Voice recording failed. Please try again."); };
      recorder.onstop = async () => {
        if (recordingRef.current !== recording) return;
        releaseRecording();
        setIsSubmitting(true);
        try {
          const { text: transcript } = await transcribeAssistantAudio(session.accessToken, new Blob(chunks, { type: recorder.mimeType }));
          if (generation === voiceGeneration.current) await submitChatMessage(transcript, "Voice");
        } catch (caught) {
          handleApiError(caught, "Could not transcribe your recording. Please try again.");
        } finally { setIsSubmitting(false); }
      };
      recorder.start();
      recording.timer = window.setTimeout(() => { if (recorder.state === "recording") recorder.stop(); }, 30000);
    } catch {
      releaseRecording();
      setError("Voice input could not start. Check microphone permissions or type your message.");
    }
  }

  function toggleVoiceInput() {
    const recording = recordingRef.current;
    if (recording?.recorder?.state === "recording") recording.recorder.stop();
    else if (recording) releaseRecording();
    else void startVoiceInput();
  }

  async function submitChatMessage(sourceText: string, mode: InputMode) {
    const normalizedText = sourceText.trim();
    if (!normalizedText || isSubmitting || (mode === "Text" && recordingRef.current)) {
      return;
    }

    if (!session) {
      router.push("/login");
      return;
    }

    if (
      mode === "Text" && !canWriteSelectedHousehold &&
      !looksLikeFinanceQuestion(normalizedText)
    ) {
      setError(
        "This household is read-only for Viewers. You can still ask finance questions.",
      );
      return;
    }

    setError(null);
    setIsSubmitting(true);
    setText("");
    setInputMode(mode);
    const previous = messages.at(-1);
    const financeContextId = previous?.role === "assistant" && previous.contextHouseholdId === selectedHouseholdId
      ? previous.financeAnswer?.contextId ?? undefined : undefined;
    appendMessage("user", normalizedText);

    try {
      const result = await sendAssistantMessage(session.accessToken, {
        text: normalizedText,
        inputMode: mode,
        householdId: selectedHouseholdId ?? undefined,
        currencyCode,
        locale: "en-IN",
        financeContextId,
      });

      appendMessage(
        "assistant",
        result.assistantMessage ?? getFallbackAssistantMessage(result),
        result.status === "Responded" ? result.financeAnswer ?? undefined : undefined,
        selectedHouseholdId,
      );

      if (result.transaction) {
        const saved = result.transactions?.length ? result.transactions : [result.transaction];
        setTransactions((current) => [
          ...saved,
          ...current.filter(
            (transaction) => !saved.some(item => item.id === transaction.id),
          ),
        ]);
        await refreshDashboardAndTransactions(session.accessToken);
      }
      if (result.goal) setGoals(current => [result.goal!, ...current.filter(goal => goal.id !== result.goal!.id)]);
    } catch (caughtError) {
      handleApiError(
        caughtError,
        "Could not reach the Spndrr API. Check that the backend is running.",
      );
    } finally {
      setIsSubmitting(false);
      setInputMode("Text");
    }
  }

  async function refreshDashboardAndTransactions(accessToken: string) {
    const [transactionResult, dashboardResult] = await Promise.all([
      listTransactions(accessToken, {
        month: transactionMonth,
        page: transactionPage?.page ?? 1,
        pageSize: transactionPageSize,
        householdId: selectedHouseholdId ?? undefined,
      }),
      getMonthlyDashboard(accessToken, {
        month: dashboardMonth,
        householdId: selectedHouseholdId ?? undefined,
      }),
    ]);

    setTransactions(transactionResult.items);
    setTransactionPage(transactionResult);
    setDashboard(dashboardResult);
  }

  function changeDashboardMonth(month: string) {
    updateQuery({ month, page: null, edit: null });
  }

  function changeTransactionMonth(month: string) {
    updateQuery({ month, page: null, edit: null });
  }

  function changeTransactionPage(page: number) {
    updateQuery({ page: String(page), edit: null });
  }

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void submitChatMessage(text, inputMode);
  }

  async function handleSaveTransaction(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (!session || !selectedTransaction || !editForm) {
      return;
    }

    const amount = Number.parseFloat(editForm.amount);
    if (!Number.isFinite(amount) || amount <= 0) {
      setError("Enter a valid amount before saving the transaction.");
      return;
    }

    setIsSavingTransaction(true);
    setError(null);

    try {
      const updated = await updateTransaction(
        session.accessToken,
        selectedTransaction.id,
        {
          amount,
          ...(editForm.kind !== (selectedTransaction.kind ?? (selectedTransaction.type === "Expense" ? "Purchase" : selectedTransaction.type)) ? { kind: editForm.kind } : {}),
          ...(editForm.accountId !== (selectedTransaction.accountId ?? null)
            ? editForm.accountId ? { accountId: editForm.accountId } : { clearAccount: true } : {}),
          ...(editForm.counterpartyAccountId !== (selectedTransaction.counterpartyAccountId ?? null)
            ? editForm.counterpartyAccountId ? { counterpartyAccountId: editForm.counterpartyAccountId } : { clearCounterpartyAccount: true } : {}),
          ...(editForm.paymentChannel !== (selectedTransaction.paymentChannel ?? "Unknown") ? { paymentChannel: editForm.paymentChannel } : {}),
          ...(editForm.categoryId && editForm.categoryId !== selectedTransaction.categoryId
            ? { categoryId: editForm.categoryId }
            : {}),
          ...(["Income", "Cashback"].includes(editForm.kind)
            ? { senderName: editForm.senderName, reason: editForm.reason }
            : {
                merchantName: editForm.merchantName,
                description: editForm.description,
              }),
          transactionDate: editForm.transactionDate,
          visibility: editForm.visibility,
        },
      );

      setTransactions((current) =>
        current.map((transaction) =>
          transaction.id === updated.id ? updated : transaction,
        ),
      );
      setEditForm(toTransactionEditForm(updated));
      appendMessage(
        "assistant",
        `Updated ${updated.reason ?? updated.description ?? "that transaction"}.`,
      );
      await refreshDashboardAndTransactions(session.accessToken);
      closeTransactionEditor();
    } catch (caughtError) {
      handleApiError(caughtError, "Could not update the transaction.");
    } finally {
      setIsSavingTransaction(false);
    }
  }

  async function handleSaveSettings(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (!session || !settingsForm) {
      return;
    }

    setIsSavingSettings(true);
    setError(null);

    try {
      const payload: UpdateUserSettingsRequest = {
        currencyCode: settingsForm.currencyCode,
        timeZone: settingsForm.timeZone,
        requireMerchantForExpenses: settingsForm.requireMerchantForExpenses,
        defaultTransactionVisibility: settingsForm.defaultTransactionVisibility,
      };
      const updated = await updateUserSettings(session.accessToken, payload);
      setSettings(updated);
      setSettingsForm(toSettingsForm(updated));
      setHouseholds(await listHouseholds(session.accessToken));
      setDashboard(
        await getMonthlyDashboard(session.accessToken, {
          month: dashboardMonth,
          householdId: selectedHouseholdId ?? undefined,
        }),
      );
    } catch (caughtError) {
      handleApiError(caughtError, "Could not save settings.");
    } finally {
      setIsSavingSettings(false);
    }
  }

  async function handleCreateHousehold(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (!session || !householdName.trim()) {
      return;
    }

    setIsSavingHousehold(true);
    setError(null);
    setHouseholdNotice(null);

    try {
      const created = await createHousehold(
        session.accessToken,
        householdName.trim(),
      );
      const householdResult = await listHouseholds(session.accessToken);
      setHouseholds(householdResult);
      setSelectedHouseholdId(created.id);
      setHouseholdName("");
      setHouseholdNotice(`${created.name} is ready.`);
    } catch (caughtError) {
      handleApiError(caughtError, "Could not create the household.");
    } finally {
      setIsSavingHousehold(false);
    }
  }

  async function handleAddMember(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (!session || !selectedHouseholdId || !memberEmail.trim()) {
      return;
    }

    setIsSavingHousehold(true);
    setError(null);
    setHouseholdNotice(null);

    try {
      await createHouseholdInvitation(
        session.accessToken,
        selectedHouseholdId,
        {
          email: memberEmail.trim(),
          role: memberRole,
        },
      );
      setHouseholds(await listHouseholds(session.accessToken));
      setSentHouseholdInvitations(
        await listSentHouseholdInvitations(
          session.accessToken,
          selectedHouseholdId,
        ),
      );
      setHouseholdNotice(`Invitation sent to ${memberEmail.trim()}.`);
      setMemberEmail("");
    } catch (caughtError) {
      handleApiError(caughtError, "Could not send that household invitation.");
    } finally {
      setIsSavingHousehold(false);
    }
  }

  async function handleSaveHouseholdSettings(
    event: FormEvent<HTMLFormElement>,
  ) {
    event.preventDefault();
    if (!session || !selectedHouseholdId || isSavingHousehold) return;

    const formData = new FormData(event.currentTarget);
    const currencyCode = String(formData.get("currencyCode") ?? "")
      .trim()
      .toUpperCase();
    const timeZone = String(formData.get("timeZone") ?? "").trim();
    setIsSavingHousehold(true);
    setHouseholdNotice(null);
    setError(null);
    try {
      const updated = await updateHouseholdSettings(
        session.accessToken,
        selectedHouseholdId,
        { currencyCode, timeZone },
      );
      setHouseholds((current) =>
        current
          ? {
              ...current,
              households: current.households.map((household) =>
                household.id === updated.id ? updated : household,
              ),
            }
          : current,
      );
      setHouseholdNotice("Household reporting settings saved.");
    } catch (caughtError) {
      handleApiError(
        caughtError,
        "Could not save household reporting settings.",
      );
    } finally {
      setIsSavingHousehold(false);
    }
  }

  async function handleInvitationResponse(
    invitationId: string,
    response: "accept" | "decline",
  ) {
    if (!session || isSavingHousehold) {
      return;
    }

    setIsSavingHousehold(true);
    setError(null);
    setHouseholdNotice(null);

    try {
      const invitation = await respondToHouseholdInvitation(
        session.accessToken,
        invitationId,
        response,
      );
      const [householdResult, invitationResult] = await Promise.all([
        listHouseholds(session.accessToken),
        listHouseholdInvitations(session.accessToken),
      ]);
      setHouseholds(householdResult);
      setHouseholdInvitations(invitationResult);
      if (response === "accept") setSelectedHouseholdId(invitation.householdId);
      setHouseholdNotice(
        response === "accept"
          ? `You joined ${invitation.householdName}.`
          : `Invitation to ${invitation.householdName} declined.`,
      );
    } catch (caughtError) {
      handleApiError(
        caughtError,
        `Could not ${response} that household invitation.`,
      );
    } finally {
      setIsSavingHousehold(false);
    }
  }

  async function handleDeleteTransaction(transaction: TransactionListItem) {
    if (!session || !canWriteSelectedHousehold) return;
    setError(null);
    try {
      const deleted = await deleteTransaction(
        session.accessToken,
        transaction.id,
      );
      setUndoTransaction(deleted);
      setTransactions((current) =>
        current.filter((item) => item.id !== transaction.id),
      );
      setDeletedTransactions((current) => [
        deleted,
        ...current.filter((item) => item.id !== transaction.id),
      ]);
      await refreshDashboardAndTransactions(session.accessToken);
    } catch (caughtError) {
      handleApiError(caughtError, "Could not move the transaction to trash.");
    }
  }

  async function handleRestoreTransaction(transaction: TransactionListItem) {
    if (!session || !canWriteSelectedHousehold) return;
    setError(null);
    try {
      const restored = await restoreTransaction(
        session.accessToken,
        transaction.id,
      );
      setDeletedTransactions((current) =>
        current.filter((item) => item.id !== transaction.id),
      );
      setUndoTransaction((current) =>
        current?.id === transaction.id ? null : current,
      );
      setTransactions((current) => [
        restored,
        ...current.filter((item) => item.id !== restored.id),
      ]);
      await refreshDashboardAndTransactions(session.accessToken);
    } catch (caughtError) {
      handleApiError(caughtError, "Could not restore the transaction.");
    }
  }

  async function handleExportData() {
    if (!session || isPrivacyWorking) return;
    setIsPrivacyWorking(true);
    setError(null);
    try {
      const exported = await downloadPrivacyExport(session.accessToken);
      await saveExport(exported.blob, exported.fileName);
    } catch (caughtError) {
      handleApiError(caughtError, "Could not export your data.");
    } finally {
      setIsPrivacyWorking(false);
    }
  }

  async function handleDeleteAccount(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!session || isPrivacyWorking) return;
    setIsPrivacyWorking(true);
    setError(null);
    try {
      await deleteAccount(session.accessToken, {
        password: deletionPassword,
        confirmation: deletionConfirmation,
      });
      clearAuthSession();
      router.push("/");
    } catch (caughtError) {
      handleApiError(caughtError, "Could not delete your account.");
    } finally {
      setIsPrivacyWorking(false);
    }
  }

  async function handleAcceptConsent() {
    if (!session || isAcceptingConsent) return;
    setIsAcceptingConsent(true);
    setError(null);
    try {
      await acceptPrivacyConsent(session.accessToken);
      saveAuthSession({ ...session, requiresPrivacyConsent: false });
    } catch (caughtError) {
      handleApiError(caughtError, "Could not record privacy consent.");
    } finally {
      setIsAcceptingConsent(false);
    }
  }

  return {
    session,
    updateQuery,
    isDesktop,
    activeSection,
    visibleSection,
    mobileMenuOpen,
    setMobileMenuOpen,
    desktopAssistantOpen,
    text,
    setText,
    inputMode,
    setInputMode,
    isSubmitting,
    isListening,
    messages,
    transactions,
    transactionPage,
    transactionMonth,
    editForm,
    setEditForm,
    deletedTransactions,
    undoTransaction,
    setUndoTransaction,
    isLoadingTransactions,
    isSavingTransaction,
    dashboardMonth,
    settings,
    settingsForm,
    setSettingsForm,
    households,
    householdInvitations,
    sentHouseholdInvitations,
    householdNotice,
    selectedHouseholdId,
    householdName,
    setHouseholdName,
    memberEmail,
    setMemberEmail,
    memberRole,
    setMemberRole,
    isSavingHousehold,
    dashboard,
    categoryCatalog,
    goals,
    commitments,
    sessionReady,
    isAcceptingConsent,
    deletionPassword,
    setDeletionPassword,
    deletionConfirmation,
    setDeletionConfirmation,
    isPrivacyWorking,
    isLoadingData,
    isLoadingDashboard,
    isSavingSettings,
    error,
    chatEndRef,
    setSelectedHouseholdId,
    desktopSection,
    mobileSection,
    selectedTransaction,
    income,
    spends,
    saved,
    currencyCode,
    selectedHousehold,
    canWriteSelectedHousehold,
    greetingName,
    signOut,
    selectTransaction,
    closeTransactionEditor,
    toggleVoiceInput,
    changeDashboardMonth,
    changeTransactionMonth,
    changeTransactionPage,
    handleSubmit,
    handleSaveTransaction,
    handleSaveSettings,
    handleCreateHousehold,
    handleAddMember,
    handleSaveHouseholdSettings,
    handleInvitationResponse,
    handleDeleteTransaction,
    handleRestoreTransaction,
    handleExportData,
    handleDeleteAccount,
    handleAcceptConsent,
    retryLoad: () => {
      if (session) void refreshAppData(session.accessToken, () => true);
    },
  };
}
