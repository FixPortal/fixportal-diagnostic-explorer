import {ExecOperationsModel} from './ExecOperationsModel';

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

// What the operator sees for each way an execution can end.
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
