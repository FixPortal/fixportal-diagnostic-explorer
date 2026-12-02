import {ExecOperationsModel} from './ExecOperationsModel';
import {UnresolvedActions} from './UnresolvedActions';

/**
 * The agent deduplicates operations on the request id, so what the model sends decides whether a
 * retry after a timeout joins the first run or starts a second one.
 */
function makeModel(executeOperation: jest.Mock) {
    const realtimeModel = {
        activeProcess: {id: 'p-1'},
        hubService: {executeOperation},
        messages: {add: jest.fn()},
        unresolvedActions: new UnresolvedActions(),
    } as any;
    const operationSets = [{id: 'ops', operations: [{signature: 'Restart(string reason)', description: '', returnType: 'void', parameters: [{name: 'reason', type: 'string'}]}]}] as any;
    const model = new ExecOperationsModel(
        realtimeModel,
        {operationSet: 'ops', getPropertyPath: () => 'Cat|Sub|Group|Name'},
        {copy: jest.fn()} as any,
        undefined,
        operationSets,
    );
    model.selectOperation(model.operations[0]);
    return model;
}

function makeSibling(first: ExecOperationsModel, executeOperation: jest.Mock) {
    // A dialog opened again over the same realtime model: a new ExecOperationsModel, the same store.
    const model = new ExecOperationsModel(
        first.realtimeModel,
        first.target,
        {copy: jest.fn()} as any,
        undefined,
        [{id: 'ops', operations: [{signature: 'Restart(string reason)', description: '', returnType: 'void', parameters: [{name: 'reason', type: 'string'}]}]}] as any,
    );
    (first.realtimeModel as any).hubService.executeOperation = executeOperation;
    model.selectOperation(model.operations[0]);
    return model;
}

const sentIds = (executeOperation: jest.Mock) =>
    executeOperation.mock.calls.map((call: any[]) => call[0].requestId);

describe('ExecOperationsModel request ids', () => {
    beforeEach(() => jest.spyOn(console, 'log').mockImplementation(() => undefined));
    afterEach(() => jest.restoreAllMocks());

    it('reuses the id when the previous attempt threw and the operation is repeated', async () => {
        const executeOperation = jest.fn()
            .mockRejectedValueOnce(new Error('timed out'))
            .mockResolvedValue({isSuccess: true, result: 'ok'});
        const model = makeModel(executeOperation);

        await model.execute();
        await model.execute();

        const [first, second] = sentIds(executeOperation);
        expect(first).toBeTruthy();
        expect(second).toBe(first);
    });

    it('reuses the id when the service answers that the outcome is unknown', async () => {
        const executeOperation = jest.fn()
            .mockResolvedValueOnce({isSuccess: false, errorMessage: 'The agent did not answer', outcomeUnknown: true})
            .mockResolvedValue({isSuccess: true, result: 'ok'});
        const model = makeModel(executeOperation);

        await model.execute();
        await model.execute();

        const [first, second] = sentIds(executeOperation);
        expect(first).toBeTruthy();
        expect(second).toBe(first);
    });

    it('keeps the id across a refusal that never reached the agent', async () => {
        const executeOperation = jest.fn()
            .mockRejectedValueOnce(new Error('timed out'))
            .mockResolvedValueOnce({isSuccess: false, errorMessage: 'Not connected to service', notSent: true})
            .mockResolvedValue({isSuccess: true, result: 'ok'});
        const model = makeModel(executeOperation);

        await model.execute();
        await model.execute();
        await model.execute();

        const ids = sentIds(executeOperation);
        expect(ids[1]).toBe(ids[0]);
        expect(ids[2]).toBe(ids[0]);
    });

    it('retires the id of an unknown attempt once the same target has been answered', async () => {
        const executeOperation = jest.fn()
            .mockRejectedValueOnce(new Error('timed out'))
            .mockResolvedValue({isSuccess: true, result: 'ok'});
        const model = makeModel(executeOperation);

        await model.execute();
        model.operations[0].parameters[0].value = 'other';
        await model.execute();
        model.operations[0].parameters[0].value = '';
        await model.execute();

        const [first, , third] = sentIds(executeOperation);
        expect(third).not.toBe(first);
    });

    it('reuses the id after the dialog is closed and opened again', async () => {
        const failing = jest.fn().mockRejectedValueOnce(new Error('timed out'));
        const model = makeModel(failing);
        await model.execute();
        const retry = jest.fn().mockResolvedValue({isSuccess: true, result: 'ok'});

        await makeSibling(model, retry).execute();

        expect(retry.mock.calls[0][0].requestId).toBe(failing.mock.calls[0][0].requestId);
    });

    it('mints a new id once an attempt has produced an answer, even a failed one', async () => {
        const executeOperation = jest.fn().mockResolvedValue({isSuccess: false, errorMessage: 'refused'});
        const model = makeModel(executeOperation);

        await model.execute();
        await model.execute();

        const [first, second] = sentIds(executeOperation);
        expect(second).toBeTruthy();
        expect(second).not.toBe(first);
    });

    it('mints a new id when the arguments change after a failed attempt', async () => {
        const executeOperation = jest.fn()
            .mockRejectedValueOnce(new Error('timed out'))
            .mockResolvedValue({isSuccess: true, result: 'ok'});
        const model = makeModel(executeOperation);

        await model.execute();
        model.operations[0].parameters[0].value = 'a different reason';
        await model.execute();

        const [first, second] = sentIds(executeOperation);
        expect(second).not.toBe(first);
    });
});

// A14: what the operator sees for each way an execution can end.
describe('ExecOperationsModel outcomes', () => {
    beforeEach(() => jest.spyOn(console, 'log').mockImplementation(() => undefined));
    afterEach(() => jest.restoreAllMocks());

    it('asks for a process and operation instead of calling the hub when none is selected', async () => {
        const executeOperation = jest.fn();
        const model = makeModel(executeOperation);
        model.activeOperation = undefined;

        await model.execute();

        expect(executeOperation).not.toHaveBeenCalled();
        expect(model.results).toBe('Select a process and an operation before executing.');
    });

    it('shows the operation result on success and "Success" when it returned none', async () => {
        const executeOperation = jest.fn()
            .mockResolvedValueOnce({isSuccess: true, result: 'restarted'})
            .mockResolvedValueOnce({isSuccess: true, result: undefined});
        const model = makeModel(executeOperation);

        await model.execute();
        expect(model.results).toBe('restarted');

        await model.execute();
        expect(model.results).toBe('Success');
    });

    it('shows the error message when the agent refuses', async () => {
        const model = makeModel(jest.fn().mockResolvedValue({isSuccess: false, errorMessage: 'not allowed'}));

        await model.execute();

        expect(model.results).toBe('not allowed');
    });

    it('shows the failure text when the hub call throws, and always clears the busy flag', async () => {
        const model = makeModel(jest.fn().mockRejectedValue(new Error('connection lost')));

        await model.execute();

        expect(model.results).toContain('connection lost');
        expect(model.executing).toBe(false);
        expect(model.executeDate).not.toBeNull();
    });
});