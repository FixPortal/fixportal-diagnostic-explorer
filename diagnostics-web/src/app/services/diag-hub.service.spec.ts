import * as signalR from '@microsoft/signalr';
import {firstValueFrom} from 'rxjs';
import {DiagHubService} from './diag-hub.service';

interface FakeConnection {
    start: jest.Mock;
    invoke: jest.Mock;
    onreconnecting: jest.Mock;
    onreconnected: jest.Mock;
    onclose: jest.Mock;
}

function fakeConnection(startImpl?: jest.Mock): FakeConnection {
    return {
        start: startImpl ?? jest.fn().mockResolvedValue(undefined),
        invoke: jest.fn().mockResolvedValue(undefined),
        onreconnecting: jest.fn(),
        onreconnected: jest.fn(),
        onclose: jest.fn(),
    };
}

function stubBuilder(...connections: FakeConnection[]): jest.Mock {
    const build = jest.fn();
    connections.forEach(c => build.mockReturnValueOnce(c));
    const withUrl = jest.fn().mockReturnThis();
    return jest.spyOn(signalR, 'HubConnectionBuilder').mockImplementation(
        () => ({withUrl, build}) as any,
    ) as unknown as jest.Mock;
}

describe('DiagHubService', () => {
    afterEach(() => jest.restoreAllMocks());

    describe('connect', () => {
        it('builds the connection, starts it, and publishes it to both subjects', async () => {
            const connection = fakeConnection();
            stubBuilder(connection);
            const service = new DiagHubService('/diagnostics', '');

            const ready = firstValueFrom(service.connectionReady);
            const started = firstValueFrom(service.connectionStarted);

            await service.connect();

            await expect(ready).resolves.toBe(connection as any);
            await expect(started).resolves.toBe(connection as any);
            expect(connection.start).toHaveBeenCalledTimes(1);
            expect(service.connection).toBe(connection as any);
            // lifecycle handlers wired exactly once
            expect(connection.onreconnecting).toHaveBeenCalledTimes(1);
            expect(connection.onclose).toHaveBeenCalledTimes(1);
        });

        it('retries until a connection starts successfully', async () => {
            jest.useFakeTimers();
            jest.spyOn(console, 'log').mockImplementation(() => undefined);
            try {
                const failing = fakeConnection(jest.fn().mockRejectedValue(new Error('refused')));
                const working = fakeConnection();
                stubBuilder(failing, working);
                const service = new DiagHubService('/diagnostics', '');

                const connected = service.connect();
                await jest.advanceTimersByTimeAsync(1000);
                await connected;

                expect(failing.start).toHaveBeenCalledTimes(1);
                expect(working.start).toHaveBeenCalledTimes(1);
                expect(service.connection).toBe(working as any);
            } finally {
                jest.useRealTimers();
            }
        });

        it('ignores a second connect() while one is already in flight', async () => {
            const connection = fakeConnection();
            const build = stubBuilder(connection);
            const service = new DiagHubService('/diagnostics', '');

            await Promise.all([service.connect(), service.connect()]);

            expect(build).toHaveBeenCalledTimes(1);
            expect(connection.start).toHaveBeenCalledTimes(1);
        });

        it('drops the dead connection and reconnects when the connection closes', async () => {
            const first = fakeConnection();
            const second = fakeConnection();
            stubBuilder(first, second);
            const service = new DiagHubService('/diagnostics', '');
            await service.connect();
            const onClose: (err?: Error) => Promise<void> = first.onclose.mock.calls[0][0];

            await onClose(new Error('lost'));

            expect(second.start).toHaveBeenCalledTimes(1);
            expect(service.connection).toBe(second as any);
        });

        it('reconnects when the connection reports it is reconnecting', async () => {
            const first = fakeConnection();
            const second = fakeConnection();
            stubBuilder(first, second);
            const service = new DiagHubService('/diagnostics', '');
            await service.connect();
            const onReconnecting: (err?: Error) => Promise<void> = first.onreconnecting.mock.calls[0][0];

            await onReconnecting(new Error('lost'));

            expect(service.connection).toBe(second as any);
        });
    });

    // A2: the SPA's credential route. The server checks this cookie before any header, so a
    // regression here locks every browser out while the header-based tests stay green.
    describe('browser API-key cookie', () => {
        const cookieWrites: string[] = [];
        let cookieAtStart = '';

        beforeEach(() => {
            cookieWrites.length = 0;
            cookieAtStart = '';
            const jar = Object.getOwnPropertyDescriptor(Document.prototype, 'cookie')!;
            Object.defineProperty(document, 'cookie', {
                configurable: true,
                get: () => jar.get!.call(document),
                set: (value: string) => {
                    cookieWrites.push(value);
                    jar.set!.call(document, value);
                },
            });
        });

        afterEach(() => {
            delete (document as any).cookie;
            document.cookie = 'Diag-Hub-Auth=; path=/; max-age=0';
        });

        function startReadingCookie(): jest.Mock {
            return jest.fn().mockImplementation(async () => {
                cookieAtStart = document.cookie;
            });
        }

        it('has the percent-encoded key in the cookie jar at the moment start() is called', async () => {
            stubBuilder(fakeConnection(startReadingCookie()));
            const service = new DiagHubService('/diagnostics', 'k&y 1/z');

            await service.connect();

            expect(cookieAtStart).toContain('Diag-Hub-Auth=k%26y%201%2Fz');
        });

        it('writes the cookie SameSite=Strict, short-lived and without Secure over http', async () => {
            stubBuilder(fakeConnection());
            const service = new DiagHubService('/diagnostics', 'secret');

            await service.connect();

            expect(cookieWrites[0]).toBe('Diag-Hub-Auth=secret; path=/; max-age=60; SameSite=Strict');
        });

        it('clears the cookie once the connection has started', async () => {
            stubBuilder(fakeConnection());
            const service = new DiagHubService('/diagnostics', 'secret');

            await service.connect();

            expect(cookieWrites).toHaveLength(2);
            expect(cookieWrites[1]).toContain('Diag-Hub-Auth=;');
            expect(cookieWrites[1]).toContain('max-age=0');
            expect(document.cookie).not.toContain('Diag-Hub-Auth=secret');
        });

        it('sends the key as the access token and with credentials', async () => {
            const withUrl = jest.fn().mockReturnThis();
            const connection = fakeConnection();
            jest.spyOn(signalR, 'HubConnectionBuilder').mockImplementation(
                () => ({withUrl, build: jest.fn().mockReturnValue(connection)}) as any,
            );
            const service = new DiagHubService('/diagnostics', 'secret');

            await service.connect();

            const options = withUrl.mock.calls[0][1];
            expect(options.withCredentials).toBe(true);
            expect(options.accessTokenFactory()).toBe('secret');
        });

        it('writes no cookie when no key is configured', async () => {
            stubBuilder(fakeConnection());
            const service = new DiagHubService('/diagnostics', '');

            await service.connect();

            expect(cookieWrites).toHaveLength(0);
        });
    });

    describe('when not connected', () => {
        const service = () => new DiagHubService('/diagnostics', '');

        it('reports a failed operation instead of throwing', async () => {
            await expect(service().setPropertyValue({} as any)).resolves.toMatchObject({
                isSuccess: false,
                errorMessage: 'Not connected to service',
                notSent: true,
            });
            await expect(service().executeOperation({} as any)).resolves.toMatchObject({
                isSuccess: false,
                errorMessage: 'Not connected to service',
                notSent: true,
            });
            await expect(service().getDrillDown({} as any)).resolves.toMatchObject({
                errorMessage: 'Not connected to service',
            });
        });

        it('returns neutral values for the retro helpers and rejects a search', async () => {
            await expect(service().deleteRecords(['m-1'])).resolves.toBe(0);
            await expect(service().retroSupportsDelete()).resolves.toBe(false);
            await expect(service().removeProcess('p-1')).resolves.toBeUndefined();
            await expect(service().cancelRetroSearch(1)).resolves.toBeUndefined();
            await expect(service().startRetroSearch({} as any)).rejects.toThrow('Not connected to service');
        });
    });

    describe('hub invocations', () => {
        let service: DiagHubService;
        let connection: FakeConnection;

        beforeEach(() => {
            service = new DiagHubService('/diagnostics', '');
            connection = fakeConnection();
            service.connection = connection as any;
        });

        it('invokes SetProperty with the supplied request, stamped with a request id', async () => {
            const request = {processId: 'p-1', propertyPath: 'Config.Timeout', value: '15'} as any;
            await service.setPropertyValue(request);
            expect(connection.invoke).toHaveBeenCalledWith('SetProperty', {
                ...request,
                requestId: expect.any(String),
            });
        });

        it('invokes ExecuteOperation with the supplied request, stamped with a request id', async () => {
            const request = {processId: 'p-1', operation: 'Restart'} as any;
            await service.executeOperation(request);
            expect(connection.invoke).toHaveBeenCalledWith('ExecuteOperation', {
                ...request,
                requestId: expect.any(String),
            });
        });

        // The id identifies the operator's action, so a caller that already has one - a retry of
        // an action the service timed out on - must keep it. Minting a fresh one there is exactly
        // the double-run the agent's guard exists to refuse.
        it('keeps a request id the caller already set', async () => {
            const request = {processId: 'p-1', operation: 'Restart', requestId: 'attempt-1'} as any;
            await service.executeOperation(request);
            expect(connection.invoke).toHaveBeenCalledWith('ExecuteOperation', request);
        });

        it('gives two separate actions different request ids', async () => {
            await service.executeOperation({processId: 'p-1', operation: 'Restart'} as any);
            await service.executeOperation({processId: 'p-1', operation: 'Restart'} as any);

            const [first, second] = connection.invoke.mock.calls.map((call: any[]) => call[1].requestId);
            expect(first).toBeTruthy();
            expect(second).not.toBe(first);
        });

        it('invokes RemoveProcess, StartRetroSearch and CancelRetroSearch', async () => {
            const query = {searchId: 7} as any;
            await service.removeProcess('p-1');
            await service.startRetroSearch(query);
            await service.cancelRetroSearch(7);

            expect(connection.invoke).toHaveBeenCalledWith('RemoveProcess', 'p-1');
            expect(connection.invoke).toHaveBeenCalledWith('StartRetroSearch', query);
            expect(connection.invoke).toHaveBeenCalledWith('CancelRetroSearch', 7);
        });

        it('returns the deleted-record count from RetroDelete', async () => {
            connection.invoke.mockResolvedValue(3);
            await expect(service.deleteRecords(['m-1', 'm-2'])).resolves.toBe(3);
            expect(connection.invoke).toHaveBeenCalledWith('RetroDelete', ['m-1', 'm-2']);
        });
    });
});
