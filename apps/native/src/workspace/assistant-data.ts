import { ApiError } from '../api/client';
import type { AssistantResponse, Transaction } from '../api/models';
import type { FinanceQuestionAnswer } from '../api/workspace-models';

export type AssistantMessage = { role: 'user' | 'assistant'; text: string; addedToTransactions?: true; transaction?: Transaction; undone?: true; financeAnswer?: FinanceQuestionAnswer; syncedContextId?: string; contextHouseholdId?: string | null };
export function initialAssistantMessages(): AssistantMessage[] {
  return [{ role: 'assistant', text: 'Tell me what you spent or received, or ask where your money went this month.' }];
}
export function userMessage(text: string): AssistantMessage {
  return { role: 'user', text: text.trim() };
}
export function buildAssistantRequest(text: string, currencyCode: string, householdId: string | null, transactionDate?: string, financeContextId?: string) {
  return { text: text.trim(), inputMode: 'Text' as const, householdId: householdId ?? undefined,
    currencyCode, locale: 'en-IN', ...(transactionDate === undefined ? {} : { transactionDate }),
    ...(financeContextId ? { financeContextId } : {}) };
}
export function responseMessage(result: AssistantResponse, householdId?: string | null): AssistantMessage {
  return { role: 'assistant', text: result.assistantMessage ?? (result.status === 'NeedsClarification'
    ? 'I need a little more detail before saving this.' : result.transaction ? 'Tracked that expense.' : 'I could not handle that message yet.'),
    ...(result.status === 'Responded' && result.transaction ? { addedToTransactions: true, transaction: result.transaction } : {}),
    ...(result.status === 'Responded' && result.financeAnswer ? { financeAnswer: result.financeAnswer, contextHouseholdId: householdId } : {}) };
}
export function financeContextFor(messages: AssistantMessage[], householdId: string | null) {
  const last = messages.at(-1);
  return last?.role === 'assistant' && last.contextHouseholdId === householdId
    ? last.financeAnswer?.contextId ?? last.syncedContextId : undefined;
}
export function looksLikeFinanceQuestion(text: string) {
  return /\b(where|when|what|which|how much|spent most|total|summary|report|compare|largest|biggest|how about)\b/i.test(text)
    || /^and\s+(?:last|this|today|yesterday|in|during|on|at|using|via|january|february|march|april|may|june|july|august|september|october|november|december)\b/i.test(text)
    || /^(?:aur\s+(?:pichle|pichhle|pichlay|last|is|iss|this)\s+(?:mahine|maheene|month)\b|और\s+(?:पिछले|इस)\s+महीने|(?:पिछले|इस)\s+महीने\s+का\s+क्या)/i.test(text);
}
export function assistantError(error: unknown) {
  return error instanceof ApiError ? error.errors.join(' ') : 'Could not reach the Spndrr API. Check that the backend is running.';
}

/** The empty state shows until the user has sent something. */
export function hasConversation(messages: AssistantMessage[]) {
  return messages.some(m => m.role === 'user');
}
export const logExamples = ['Spent 450 on groceries at More', 'Got salary 1,24,500 today', 'Paid 1,200 for Netflix and Spotify'] as const;
export const askExamples = ['Where did my money go?', 'How much on dining?'] as const;
