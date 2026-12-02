import {ExecOperationsModel} from './ExecOperationsModel';

/**
 * The agent deduplicates operations on the request id, so what the model sends decides whether a
 * retry after a timeout joins the first run or starts a second one.
 */
function makeModel(executeOperation: jest.Mock) {
    const realtimeModel = {
        activeProcess: {id: 'p-1'},
        hubService: {executeOperation},
        messages: {add: jest.fn()},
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