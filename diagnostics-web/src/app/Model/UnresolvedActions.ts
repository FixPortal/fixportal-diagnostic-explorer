import {newRequestId} from '../services/diag-hub.service';
import {OperationResponse} from './SetPropertyRequest';

/** One operator action as the agent will see it: what it targets, what it asks, and the id it carries. */
export interface ActionAttempt {
    target: string;
    payload: string;
    requestId: string;
}

/**
 * Request ids of actions whose outcome the operator never saw (the hub call threw, or the service
 * said the outcome is unknown). The agent may still be running such an action, so retrying it must
 * reuse its id and join that run.
 *
 * Kept per TARGET (process, drill-down, path), holding the payload it asked for. Any definitive
 * answer for the target retires the entry, because the target has moved on: reusing the old id
 * after that would hand back the old cached result without running the retry. A retry with a
 * different payload is a different intent and gets a new id.
 */
export class UnresolvedActions {
    private readonly byTarget = new Map<string, { payload: string; requestId: string }>();

    begin(target: string, payload: string): ActionAttempt {
        const held = this.byTarget.get(target);
        return {target, payload, requestId: held?.payload === payload ? held.requestId : newRequestId()};
    }

    /** The call threw: the outcome is unknown. */
    threw(attempt: ActionAttempt): void {
        this.byTarget.set(attempt.target, {payload: attempt.payload, requestId: attempt.requestId});
    }

    /** The call returned. Only an answer the agent gave retires the entry; a refusal before sending changes nothing. */
    answered(attempt: ActionAttempt, result: OperationResponse): void {
        if (result.notSent) return;
        if (result.outcomeUnknown) this.threw(attempt);
        else this.byTarget.delete(attempt.target);
    }
}
