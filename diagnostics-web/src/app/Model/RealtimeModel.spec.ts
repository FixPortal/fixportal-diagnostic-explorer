import {DatePipe} from '@angular/common';
import {RealtimeModel} from './RealtimeModel';
import {DiagnosticResponse, OperationSet, PropertyBag} from './DiagResponse';
import {DiagProcess} from './DiagProcess';
import {Level} from './Level';
import {LogStreamEvent, LogStreamInitialization, LogStreamRoute} from './LogStream';

/**
 * A fake hub connection that records the handlers RealtimeModel registers via
 * `connection.on(name, handler)`, so a test can fire an inbound message by
 * invoking the captured handler directly.
 */
function makeConnection() {
    const handlers: Record<string, (...args: any[]) => void> = {};
    return {
        on: jest.fn((name: string, handler: (...args: any[]) => void) => {
            handlers[name] = handler;
        }),
        invoke: jest.fn().mockResolvedValue(undefined),
        handlers,
    };
}

/**
 * A fake DiagHubService. connectionReady / connectionStarted capture their
 * subscriber so the test can emit a connection on demand and exercise the
 * wiring set up in the model's constructor.
 */
function makeHub() {
    let readyCb: ((c: any) => void) | undefined;
    let startedCb: ((c: any) => void) | undefined;
    return {
        connectionReady: {subscribe: jest.fn((cb: (c: any) => void) => (readyCb = cb))},
        connectionStarted: {subscribe: jest.fn((cb: (c: any) => void) => (startedCb = cb))},
        connection: {invoke: jest.fn().mockResolvedValue(undefined)},
        setPropertyValue: jest.fn().mockResolvedValue({}),
        removeProcess: jest.fn().mockResolvedValue(undefined),
        emitReady(c: any) { readyCb?.(c); },
        emitStarted(c: any) { startedCb?.(c); },
    };
}

function makeModel(hub = makeHub(), dialog = {open: jest.fn()}, messages = {add: jest.fn()}) {
    const model = new RealtimeModel(hub as any, new DatePipe('en-US'), dialog as any, messages as any);
    return {model, hub, dialog, messages};
}

function proc(id: string, name: string, state = 'Online', machine = 'SRV', user = 'svc') {
    return {id, processName: name, machineName: machine, userName: user, state} as any;
}

/**
 * Microsoft.Extensions.Logging ordinals, which is what an agent actually puts on the wire. The
 * grid's `Level` scale is the DISPLAY scale and the two are mapped, not equal.
 */
const WireLevel = {TRACE: 0, DEBUG: 1, INFO: 2, WARN: 3, ERROR: 4, CRITICAL: 5} as const;

let nextSequence = 1;

/**
 * A log event that routes to one fixed destination.
 *
 * Events no longer carry their sink; the routing sent with the stream decides it. So a test that
 * wants an event under Disk/IO says so through a route, which is also what the running system
 * does.
 */
function logEvt(over: Partial<LogStreamEvent> = {}): LogStreamEvent {
    return {
        streamId: 'stream-1',
        sequence: nextSequence++,
        timestampUtc: '2026-09-08T10:00:00.000Z',
        loggerCategory: 'App.Worker',
        level: WireLevel.INFO,
        eventId: 0,
        ...over,
    };
}

function routeTo(category: string, name: string, over: Partial<LogStreamRoute> = {}): LogStreamRoute {
    return {
        order: 0,
        loggerName: '*',
        loggerNameMatchMode: 'Wildcard',
        stopProcessing: false,
        destinations: [{
            category: {source: 'Fixed', value: category},
            name: {source: 'Fixed', value: name},
        }],
        ...over,
    };
}

function initialization(routes: LogStreamRoute[], events: LogStreamEvent[] = []): LogStreamInitialization {
    return {
        streamId: 'stream-1',
        routing: {matchMode: 'AllMatches', routes},
        replayEvents: events,
        highWatermark: 0,
        maxEvents: 1000,
        maxAgeMinutes: 60,
    };
}

describe('RealtimeModel', () => {
    describe('process list filtering', () => {
        it('filters processes by online state and search text', () => {
            const {model} = makeModel();

            model.displayProcesses([
                proc('1', 'OrderWorker', 'Online'),
                proc('2', 'AuditWorker', 'Offline'),
            ]);

            // onlineOnly defaults true, so the offline process is already excluded.
            expect(model.filteredProcesses.map(p => p.id)).toEqual(['1']);

            model.processSearch = 'order';

            expect(model.filteredProcesses.map(p => p.id)).toEqual(['1']);
        });

        it('shows every process, online or not, once onlineOnly is cleared', () => {
            const {model} = makeModel();
            model.displayProcesses([
                proc('1', 'OrderWorker', 'Online'),
                proc('2', 'AuditWorker', 'Offline'),
            ]);

            model.onlineOnly = false;

            expect(model.filteredProcesses.map(p => p.id).sort()).toEqual(['1', '2']);
        });

        it('falls back to an escaped regex when the search text is not a valid pattern', () => {
            const {model} = makeModel();
            model.displayProcesses([
                proc('1', 'Worker(1)', 'Online'),
                proc('2', 'Worker(2)', 'Online'),
            ]);

            // 'Worker(1' has an unbalanced paren — an invalid regex; createFilterRegex
            // must escape it and match literally rather than throw.
            model.processSearch = 'Worker(1';

            expect(model.filteredProcesses.map(p => p.id)).toEqual(['1']);
        });

        it('removes a process from both the full and filtered lists', () => {
            const {model} = makeModel();
            model.displayProcesses([
                proc('1', 'OrderWorker'),
                proc('2', 'PayWorker'),
            ]);

            model.removeProcess('1');

            expect(model.allProcesses.map(p => p.id)).toEqual(['2']);
            expect(model.filteredProcesses.map(p => p.id)).toEqual(['2']);
        });

        it('resets the search when Escape is pressed and ignores other keys', () => {
            const {model} = makeModel();
            model.processSearch = 'order';

            model.handleKeyDown({key: 'a'} as KeyboardEvent);
            expect(model.processSearch).toBe('order');

            model.handleKeyDown({key: 'Escape'} as KeyboardEvent);
            expect(model.processSearch).toBeNull();
        });
    });

    describe('SignalR wiring', () => {
        it('registers a handler for each inbound message on connectionReady', () => {
            const {hub} = makeModel();
            const connection = makeConnection();

            hub.emitReady(connection);

            expect(Object.keys(connection.handlers).sort()).toEqual([
                'InitializeLogStream', 'RemoveProcess', 'SetProcesses', 'ShowDiagnostics',
                'ShowDiagnosticsError', 'StreamLogEvents', 'UpdateProcess',
            ]);
        });

        it('routes SetProcesses to a full process refresh', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);

            connection.handlers['SetProcesses']([proc('1', 'OrderWorker'), proc('2', 'PayWorker')]);

            expect(model.allProcesses.map(p => p.id).sort()).toEqual(['1', '2']);
        });

        it('routes UpdateProcess to a merge that keeps existing processes', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            connection.handlers['SetProcesses']([proc('1', 'OrderWorker', 'Online'), proc('2', 'PayWorker', 'Online')]);

            connection.handlers['UpdateProcess'](proc('1', 'OrderWorker', 'Offline'));

            // Both processes remain; the update is applied in place, not replaced wholesale.
            expect(model.allProcesses.map(p => p.id).sort()).toEqual(['1', '2']);
            expect(model.allProcesses.find(p => p.id === '1')!.state).toBe('Offline');
        });

        it('routes RemoveProcess to a removal', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            connection.handlers['SetProcesses']([proc('1', 'OrderWorker'), proc('2', 'PayWorker')]);

            connection.handlers['RemoveProcess']('1');

            expect(model.allProcesses.map(p => p.id)).toEqual(['2']);
        });

        it('routes ShowDiagnosticsError to a snackbar', () => {
            const {model, hub, messages} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('p-1', 'Active');

            connection.handlers['ShowDiagnosticsError']('p-1', 'boom');

            expect(messages.add).toHaveBeenCalledWith(expect.objectContaining({ detail: 'boom' }));
        });

        it('resends the desired process set when the connection (re)starts', async () => {
            const {model, hub} = makeModel();
            model.activeProcess = proc('p-7', 'Worker');

            hub.emitStarted(hub.connection);
            await Promise.resolve();

            expect(hub.connection.invoke).toHaveBeenCalledWith('SetSubscriptions', ['p-7']);
        });

        it('keeps a retained drilldown subscribed when selection changes', async () => {
            const {model, hub} = makeModel();
            const processA = proc('a', 'A');
            const processB = proc('b', 'B');

            await model.selectProcess(processA);
            const release = model.retainProcessEvents('a');
            await model.selectProcess(processB);

            expect(hub.connection.invoke).toHaveBeenLastCalledWith('SetSubscriptions', ['a', 'b']);
            release();
            release();
            await Promise.resolve();
            expect(hub.connection.invoke).toHaveBeenLastCalledWith('SetSubscriptions', ['b']);
        });

        it('surfaces a rejected desired subscription update', async () => {
            const {model, hub, messages} = makeModel();
            hub.connection.invoke.mockResolvedValue(false);

            await model.selectProcess(proc('p-1', 'Worker'));

            expect(messages.add).toHaveBeenCalledWith(expect.objectContaining({severity: 'error'}));
        });

        it('drops owners removed by an authoritative list before reconnecting', async () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            model.displayProcesses([proc('a', 'A'), proc('b', 'B')]);
            model.activeProcess = proc('b', 'B');
            model.retainProcessEvents('a');
            (hub as any).connection = undefined;

            model.displayProcesses([proc('b', 'B')]);
            hub.connection = connection;
            hub.emitStarted(connection);
            await Promise.resolve();
            await Promise.resolve();

            expect(connection.invoke).toHaveBeenCalledWith('SetSubscriptions', ['b']);
        });

        it('finishes a deferred update with the latest selection after a retained owner releases', async () => {
            const {model, hub} = makeModel();
            let resolve!: (value: boolean) => void;
            hub.connection.invoke.mockReturnValueOnce(new Promise<boolean>(done => resolve = done));

            const selectingA = model.selectProcess(proc('a', 'A'));
            await Promise.resolve();
            const releaseA = model.retainProcessEvents('a');
            const selectingB = model.selectProcess(proc('b', 'B'));
            releaseA();
            resolve(true);
            await selectingA;
            await selectingB;

            expect(hub.connection.invoke).toHaveBeenLastCalledWith('SetSubscriptions', ['b']);
        });

        it('resends the latest union on a new connection when the prior invoke settles late', async () => {
            const {model, hub} = makeModel();
            const oldConnection = hub.connection;
            let resolveOld!: (value: boolean) => void;
            oldConnection.invoke.mockReturnValueOnce(new Promise<boolean>(done => resolveOld = done));
            const selecting = model.selectProcess(proc('a', 'A'));
            await Promise.resolve();
            const freshConnection = makeConnection();
            (hub as any).connection = freshConnection;
            hub.emitStarted(freshConnection);
            resolveOld(true);
            await selecting;

            expect(freshConnection.invoke).toHaveBeenCalledWith('SetSubscriptions', ['a']);
        });
    });

    describe('displayRealtimeDiags', () => {
        it('groups property bags into sorted categories and stores the operation sets', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('p-1', 'Active');

            const response = new DiagnosticResponse();
            response.propertyBags = [
                Object.assign(new PropertyBag(), {name: 'b', category: 'Zeta'}),
                Object.assign(new PropertyBag(), {name: 'a', category: 'Alpha'}),
            ];
            response.operationSets = [Object.assign(new OperationSet(), {id: 'ops-1'})];

            connection.handlers['ShowDiagnostics']('p-1', response);

            expect(model.categories.map(c => c.name)).toEqual(['Alpha', 'Zeta']);
            expect(model.operationSets.map(o => o.id)).toEqual(['ops-1']);
            expect(model.titleMessage).toMatch(/^Received at /);
        });

        it('updates an existing category in place on a subsequent diagnostics push', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('p-1', 'Active');

            const first = new DiagnosticResponse();
            first.propertyBags = [Object.assign(new PropertyBag(), {name: 'a', category: 'Alpha'})];
            connection.handlers['ShowDiagnostics']('p-1', first);
            const original = model.categories.find(c => c.name === 'Alpha')!;

            const second = new DiagnosticResponse();
            second.propertyBags = [Object.assign(new PropertyBag(), {name: 'a2', category: 'Alpha'})];
            connection.handlers['ShowDiagnostics']('p-1', second);

            // Same CategoryModel instance is retained and its property data refreshed,
            // rather than the category being recreated.
            const updated = model.categories.find(c => c.name === 'Alpha')!;
            expect(updated).toBe(original);
            expect(updated.propData.map(p => p.name)).toEqual(['a2']);
        });

        it('ignores a ShowDiagnostics frame for a non-active process (id guard)', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('p-1', 'Active');

            const response = new DiagnosticResponse();
            response.propertyBags = [Object.assign(new PropertyBag(), {name: 'a', category: 'Alpha'})];

            // A late frame for a different (previously-selected) process must not overwrite the view.
            connection.handlers['ShowDiagnostics']('p-OTHER', response);

            expect(model.categories).toEqual([]);
        });
    });

    describe('log stream', () => {
        beforeEach(() => {
            jest.useFakeTimers();
            jest.setSystemTime(new Date('2026-09-08T10:00:00.000Z'));
        });

        afterEach(() => jest.useRealTimers());

        it('shows fixed destinations even before they receive an event', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')]));

            const sink = model.categories.find(category => category.name === 'Disk')?.eventSinks[0];
            expect(sink?.name).toBe('IO');
            expect(sink?.events).toEqual([]);
        });

        it('keeps a surviving sink and its filter state while a routing snapshot is replaced', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt()]));
            const sink = model.categories.find(category => category.name === 'Disk')!.eventSinks[0];
            sink.isExpanded = false;
            sink.filterCriteria.searchText = 'needle';

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt({sequence: 9})]));

            const replacement = model.categories.find(category => category.name === 'Disk')!.eventSinks[0];
            expect(replacement).toBe(sink);
            expect(replacement.isExpanded).toBe(false);
            expect(replacement.filterCriteria.searchText).toBe('needle');
            expect(replacement.events.map(event => event.id)).toEqual([9]);
        });

        it('removes destinations excluded by a replacement routing snapshot', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt({sequence: 1})]));

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Net', 'Http')], [logEvt({sequence: 1})]));

            expect(model.categories.find(category => category.name === 'Disk')).toBeUndefined();
            expect(model.categories.find(category => category.name === 'Net')?.eventSinks[0].events).toHaveLength(1);
        });

        it('derives destinations from retained records and restores a process projection after switching back', async () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', '', {
                destinations: [{
                    category: {source: 'Fixed', value: 'Disk'},
                    name: {source: 'LoggerSuffix'},
                }],
            })], [logEvt()]));

            await model.selectProcess(proc('other', 'Other'));
            await model.selectProcess(proc('active', 'Worker'));

            expect(model.getProcessEventStore('active').events).toHaveLength(1);
            const sink = model.categories.find(category => category.name === 'Disk')?.eventSinks[0];
            expect(sink?.name).toBe('App.Worker');
            expect(sink?.events).toHaveLength(1);
        });

        it('prunes every store on the maintenance tick and clears an expired selected event', async () => {
            jest.useFakeTimers();
            jest.setSystemTime(new Date('2026-09-08T10:00:00.000Z'));
            try {
                const {model, hub} = makeModel();
                const connection = makeConnection();
                hub.emitReady(connection);
                model.activeProcess = proc('active', 'Worker');
                connection.handlers['InitializeLogStream']('active', {...initialization([
                    routeTo('Disk', '', {destinations: [{
                        category: {source: 'Fixed', value: 'Disk'},
                        name: {source: 'LoggerSuffix'},
                    }]})
                ], [logEvt()]), maxAgeMinutes: 1});
                const selected = model.categories.find(category => category.name === 'Disk')!.eventSinks[0].events[0];
                model.setCurrentEvent(selected);

                await model.start();
                jest.setSystemTime(new Date('2026-09-08T10:01:00.001Z'));
                // Exercise the one-second callback directly; Zone's RxJS scheduler has a separate
                // fake-timer queue, while the model behaviour belongs to this maintenance method.
                (model as any).checkEventSeverityLevels();

                expect(model.getProcessEventStore('active').events).toEqual([]);
                expect(model.categories.find(category => category.name === 'Disk')).toBeUndefined();
                expect(model.selectedEvent).toBeUndefined();
                expect(model.traceScopeVisible).toBe(false);
                model.severityCheckSubscription?.unsubscribe();
            } finally {
                jest.useRealTimers();
            }
        });

        it('keeps the selected trace-scope tree when a retained record is unchanged', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt({
                detail: '[00.000] [00.000] BEGIN Outer\n[00.001] [00.001] BEGIN Inner\n[00.002] [00.001] END Inner\n[00.003] [00.001] END Outer'
            })]));
            const selected = model.categories.find(category => category.name === 'Disk')!.eventSinks[0].events[0];
            model.setCurrentEvent(selected);
            const region = selected.region!;
            region.expanded = false;
            region.childRegions[0].expanded = true;

            (model as any).checkEventSeverityLevels();

            expect(model.selectedEvent).toBe(selected);
            expect(selected.region).toBe(region);
            expect(selected.region?.expanded).toBe(false);
            expect(selected.region?.childRegions[0].expanded).toBe(true);
        });

        it('keeps the active category selected when a preceding projection disappears', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([
                routeTo('Alpha', 'A'), routeTo('Beta', 'B')
            ]));
            model.handleSelectedTabChanged(1);
            model.selectedIndex = 1;

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Beta', 'B')]));

            expect(model.activeCat?.name).toBe('Beta');
            expect(model.selectedIndex).toBe(0);
        });

        it('selects an available category when the active projection disappears', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([
                routeTo('Alpha', 'A'), routeTo('Beta', 'B')
            ]));
            model.handleSelectedTabChanged(1);

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Alpha', 'A')]));

            expect(model.activeCat?.name).toBe('Alpha');
            expect(model.selectedIndex).toBe(0);
        });

        it('does not revive a severity after its five-minute display timeout while the record remains retained', () => {
            jest.useFakeTimers();
            jest.setSystemTime(new Date('2026-09-08T10:00:00.000Z'));
            try {
                const {model, hub} = makeModel();
                const connection = makeConnection();
                hub.emitReady(connection);
                model.activeProcess = proc('active', 'Worker');
                connection.handlers['InitializeLogStream']('active', {...initialization([
                    routeTo('Disk', 'IO')
                ], [logEvt({level: WireLevel.WARN})]), maxAgeMinutes: 10});

                jest.setSystemTime(new Date('2026-09-08T10:05:00.001Z'));
                (model as any).checkEventSeverityLevels();
                (model as any).checkEventSeverityLevels();

                expect(model.categories.find(category => category.name === 'Disk')!.worstSev).toBe(0);
            } finally {
                jest.useRealTimers();
            }
        });

        it('refreshes severity timeout when another retained event arrives at the current maximum', () => {
            jest.useFakeTimers();
            jest.setSystemTime(new Date('2026-09-08T10:00:00.000Z'));
            try {
                const {model, hub} = makeModel();
                const connection = makeConnection();
                hub.emitReady(connection);
                model.activeProcess = proc('active', 'Worker');
                connection.handlers['InitializeLogStream']('active', {...initialization([
                    routeTo('Disk', 'IO')
                ], [logEvt({sequence: 1, level: WireLevel.WARN})]), maxAgeMinutes: 10});

                jest.setSystemTime(new Date('2026-09-08T10:04:00.000Z'));
                connection.handlers['StreamLogEvents']('active', [logEvt({
                    sequence: 2, level: WireLevel.WARN, timestampUtc: '2026-09-08T10:04:00.000Z'
                })]);
                jest.setSystemTime(new Date('2026-09-08T10:05:00.001Z'));
                (model as any).checkEventSeverityLevels();

                expect(model.categories.find(category => category.name === 'Disk')!.worstSev).toBe(Level.WARN);
            } finally {
                jest.useRealTimers();
            }
        });

        it('prunes inactive process projections with their expired stores', () => {
            jest.useFakeTimers();
            jest.setSystemTime(new Date('2026-09-08T10:00:00.000Z'));
            try {
                const {model, hub} = makeModel();
                const connection = makeConnection();
                hub.emitReady(connection);
                model.activeProcess = proc('a', 'A');
                connection.handlers['InitializeLogStream']('a', {...initialization([
                    routeTo('Disk', 'IO')
                ], [logEvt({sequence: 1})]), maxAgeMinutes: 1});
                const firstKey = [...(model as any).eventModels.keys()][0];
                model.activeProcess = proc('b', 'B');
                connection.handlers['InitializeLogStream']('b', {...initialization([
                    routeTo('Disk', 'IO')
                ], [logEvt({sequence: 2})]), maxAgeMinutes: 1});

                jest.setSystemTime(new Date('2026-09-08T10:01:00.001Z'));
                (model as any).checkEventSeverityLevels();

                expect(model.getProcessEventStore('a').events).toEqual([]);
                expect(model.getProcessEventStore('b').events).toEqual([]);
                expect((model as any).eventModels.has(firstKey)).toBe(false);
            } finally {
                jest.useRealTimers();
            }
        });

        it('projects a configured retention count above 500 into the sink without a second cap', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            const events = Array.from({length: 600}, (_, sequence) => logEvt({sequence}));

            connection.handlers['InitializeLogStream']('active', {...initialization([routeTo('Disk', 'IO')], events), maxEvents: 1_200});

            expect(model.logStreamEvents).toHaveLength(600);
            expect(model.categories.find(category => category.name === 'Disk')!.eventSinks[0].events).toHaveLength(600);
        });

        it('retains a bounded raw projection, deduplicates replay, and fences process and stream changes', async () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            const events = Array.from({length: 501}, (_, sequence) => logEvt({sequence}));
            connection.handlers['InitializeLogStream']('active', {...initialization([], events), maxEvents: 500});
            expect(model.logStreamEvents).toHaveLength(500);
            expect(model.logStreamEvents[0].sequence).toBe(500);
            expect(model.logStreamEvents.at(-1)?.sequence).toBe(1);
            connection.handlers['StreamLogEvents']('active', [events[500], logEvt({streamId: 'old'})]);
            expect(model.logStreamEvents).toHaveLength(500);
            expect(model.logStreamEvents[0]).toBe(events[500]);
            connection.handlers['InitializeLogStream']('active', {
                ...initialization([], [logEvt({streamId: 'new', sequence: 1})]), streamId: 'new'
            });
            expect(model.logStreamEvents.map(event => event.streamId)).toEqual(['new']);
            await model.selectProcess(proc('other', 'Other'));
            expect(model.logStreamEvents).toEqual([]);
            connection.handlers['StreamLogEvents']('active', [logEvt()]);
            expect(model.logStreamEvents).toEqual([]);
        });

        it('retains streams for a visible nonselected process and ignores frames after its removal', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.displayProcesses([proc('active', 'Worker'), proc('other', 'Other')]);
            model.activeProcess = proc('active', 'Worker');
            const release = model.retainProcessEvents('other');
            connection.handlers['InitializeLogStream']('other', initialization([routeTo('Cat', 'Sink')]));

            connection.handlers['StreamLogEvents']('other', [logEvt()]);

            expect(model.getProcessEventStore('other').events).toHaveLength(1);
            model.removeProcess('other');
            connection.handlers['StreamLogEvents']('other', [logEvt()]);

            expect(model.getProcessEventStore('other').events).toEqual([]);
            release();
        });

        it('does not recreate the last removed process from a stale initialization', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.displayProcesses([proc('a', 'A')]);
            connection.handlers['InitializeLogStream']('a', initialization([routeTo('Cat', 'Sink')]));
            model.removeProcess('a');

            connection.handlers['InitializeLogStream']('a', initialization([routeTo('Cat', 'Sink')], [logEvt()]));

            expect(model.findProcessEventStore('a')).toBeUndefined();
        });

        it('clears owners when an authoritative list becomes empty', () => {
            const {model} = makeModel();
            model.displayProcesses([proc('a', 'A')]);
            model.retainProcessEvents('a');

            model.displayProcesses([]);

            expect((model as any).retainedProcessEventOwners.has('a')).toBe(false);
            expect(model.isProcessRemoved('a')).toBe(true);
        });

        it('places an event under the destination its route resolves to', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([
                routeTo('Disk', 'IO', {order: 0, loggerName: 'App.Disk', loggerNameMatchMode: 'Prefix'}),
                routeTo('Net', 'Http', {order: 1, loggerName: 'App.Net', loggerNameMatchMode: 'Prefix'}),
            ]));

            connection.handlers['StreamLogEvents']('active', [
                logEvt({loggerCategory: 'App.Disk.Reader', level: WireLevel.WARN}),
                logEvt({loggerCategory: 'App.Net.Client', level: WireLevel.INFO}),
            ]);

            expect(model.categories.map(c => c.name).sort()).toEqual(['Disk', 'Net']);
            // worstSev is the max event level in the category.
            expect(model.categories.find(c => c.name === 'Disk')!.worstSev).toBe(Level.WARN);
            expect(model.categories.find(c => c.name === 'Net')!.worstSev).toBe(Level.INFO);
        });

        it('shows an event under every destination it routes to', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([
                routeTo('Disk', 'IO', {order: 0}),
                routeTo('All', 'Everything', {order: 1}),
            ]));

            connection.handlers['StreamLogEvents']('active', [logEvt()]);

            expect(model.categories.map(c => c.name).sort()).toEqual(['All', 'Disk']);
        });

        it('drops an event that no route matches', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([
                routeTo('Disk', 'IO', {loggerName: 'App.Disk', loggerNameMatchMode: 'Prefix'}),
            ]));

            connection.handlers['StreamLogEvents']('active', [logEvt({loggerCategory: 'App.Net'})]);

            expect(model.categories.find(category => category.name === 'Disk')?.eventSinks[0].events).toEqual([]);
        });

        it('shows a Trace event as Trace, not as an error', () => {
            // Wire level 0 is falsy. It used to trip a "no level set, default it to ERROR" guard,
            // so the quietest events in the system rendered as the loudest.
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')]));

            connection.handlers['StreamLogEvents']('active', [logEvt({level: WireLevel.TRACE})]);

            expect(model.categories.find(c => c.name === 'Disk')!.worstSev).toBe(Level.TRACE);
        });

        it('maps a wire level onto the display scale the grid reads', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');
            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')]));

            connection.handlers['StreamLogEvents']('active', [logEvt({level: WireLevel.ERROR})]);

            // Unmapped this would be 4, far below Level.VERBOSE, and render as 'Unknown'.
            expect(model.categories.find(c => c.name === 'Disk')!.worstSev).toBe(Level.ERROR);
        });

        it('replaces the existing sinks when a new initialization arrives', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt()]));
            const firstSink = model.categories.find(c => c.name === 'Disk')!.eventSinks[0];

            connection.handlers['InitializeLogStream']('active', initialization([routeTo('Disk', 'IO')], [logEvt()]));
            const secondSink = model.categories.find(c => c.name === 'Disk')!.eventSinks[0];

            // The records reset authoritatively, while the surviving destination keeps its view state.
            expect(secondSink).toBe(firstSink);
        });

        it('applies the events replayed with an initialization', () => {
            const {model, hub} = makeModel();
            const connection = makeConnection();
            hub.emitReady(connection);
            model.activeProcess = proc('active', 'Worker');

            connection.handlers['InitializeLogStream'](
                'active',
                initialization([routeTo('Disk', 'IO')], [logEvt({level: WireLevel.WARN})])
            );

            expect(model.categories.find(c => c.name === 'Disk')!.worstSev).toBe(Level.WARN);
        });
    });

    describe('selection and display state', () => {
        it('clears active-process state when the active process is removed', () => {
            const {model} = makeModel();
            const active = proc('p-1', 'Worker');
            const selected = {isSelected: true} as any;

            model.activeProcess = active;
            model.filteredProcesses = [active];
            model.allProcesses = [active];
            model.categories = [{name: 'A'} as any];
            model.activeCat = model.categories[0];
            model.selectedEvent = selected;
            model.traceScopeVisible = true;

            model.removeProcess('p-1');

            expect(model.activeProcess).toBeNull();
            expect(model.categories).toEqual([]);
            expect(model.activeCat).toBeUndefined();
            expect(model.selectedEvent).toBeUndefined();
            expect(selected.isSelected).toBe(false);
            expect(model.traceScopeVisible).toBe(false);
        });

        it('selects an event and opens the trace scope', () => {
            const {model} = makeModel();
            const previous = {isSelected: true} as any;
            const next = {isSelected: false} as any;
            model.selectedEvent = previous;

            model.setCurrentEvent(next);

            expect(previous.isSelected).toBe(false);
            expect(next.isSelected).toBe(true);
            expect(model.selectedEvent).toBe(next);
            expect(model.traceScopeVisible).toBe(true);
        });

        it('selects the event under the pointer only while the primary button is held', () => {
            const {model} = makeModel();
            const item = {isSelected: false} as any;

            model.handleMouseOver(item, {buttons: 0} as MouseEvent);
            expect(model.selectedEvent).toBeUndefined();

            model.handleMouseOver(item, {buttons: 1} as MouseEvent);
            expect(model.selectedEvent).toBe(item);
        });

        it('hides the trace scope', () => {
            const {model} = makeModel();
            model.traceScopeVisible = true;

            model.hideTraceScope();

            expect(model.traceScopeVisible).toBe(false);
        });

        it('switches the active tab between realtime and retro', () => {
            const {model} = makeModel();

            model.viewRetro();
            expect(model.tabIndex).toBe(1);

            model.viewRealtime();
            expect(model.tabIndex).toBe(0);
        });

        it('tracks the active category by selected tab index', () => {
            const {model} = makeModel();
            model.categories = [{name: 'A'} as any, {name: 'B'} as any];

            model.handleSelectedTabChanged(1);

            expect(model.activeCat?.name).toBe('B');
        });

        it('expands all of the active category when some are collapsed, and collapses when all are expanded', () => {
            const {model} = makeModel();
            model.activeCat = {
                subCats: [{isExpanded: true}, {isExpanded: false}],
                eventSinks: [{isExpanded: true}],
            } as any;

            model.expandCollapse();
            // mixed -> not all expanded -> expand everything
            expect(model.activeCat!.subCats.every(s => s.isExpanded)).toBe(true);
            expect(model.activeCat!.eventSinks.every(s => s.isExpanded)).toBe(true);

            model.expandCollapse();
            // now all expanded -> collapse everything
            expect(model.activeCat!.subCats.every(s => s.isExpanded)).toBe(false);
            expect(model.activeCat!.eventSinks.every(s => s.isExpanded)).toBe(false);
        });

        it('derives the main message and css class from the active process', () => {
            const {model} = makeModel();

            expect(model.mainMessage).toBe('');
            expect(model.mainMessageClass).toBe('');

            // mainMessage reads the DiagProcess.title getter, so use a real instance.
            model.activeProcess = new DiagProcess(proc('p-1', 'Worker', 'Online', 'SRV01', 'svc'));

            expect(model.mainMessage).toBe('SRV01/svc/Worker');
            expect(model.mainMessageClass).toBe('title-online');
        });
    });

    describe('process subscription and property setting', () => {
        it('subscribes to a process when it is selected', async () => {
            const {model, hub} = makeModel();

            await model.selectProcess(proc('p-1', 'Worker'));

            expect(model.activeProcess?.id).toBe('p-1');
            expect(hub.connection.invoke).toHaveBeenCalledWith('SetSubscriptions', ['p-1']);
        });

        it('opens an error dialog when setPropertyValue returns an error message', async () => {
            const hub = makeHub();
            hub.setPropertyValue.mockResolvedValue({errorMessage: 'Denied'});
            const {model, dialog, messages} = makeModel(hub);
            model.activeProcess = proc('p-1', 'Worker');

            await model.setPropertyValue({getPropertyPath: () => 'Config.Timeout'} as any, '15');

            expect(dialog.open).toHaveBeenCalled();
            expect(messages.add).not.toHaveBeenCalled();
        });

        it('opens an error dialog when setPropertyValue throws', async () => {
            const hub = makeHub();
            hub.setPropertyValue.mockRejectedValue(new Error('network'));
            const {model, dialog, messages} = makeModel(hub);
            model.activeProcess = proc('p-1', 'Worker');

            await model.setPropertyValue({getPropertyPath: () => 'Config.Timeout'} as any, '15');

            expect(dialog.open).toHaveBeenCalled();
            expect(messages.add).not.toHaveBeenCalled();
        });

        it('does not report success when a setter refuses without an error message', async () => {
            const hub = makeHub();
            hub.setPropertyValue.mockResolvedValue({isSuccess: false, errorMessage: ''});
            const {model, dialog, messages} = makeModel(hub);
            model.activeProcess = proc('p-1', 'Worker');
            const result = await model.setPropertyValue({getPropertyPath: () => 'Config.Timeout'} as any, '15');
            expect(result).toBe(false);
            expect(dialog.open).toHaveBeenCalled();
            expect(messages.add).not.toHaveBeenCalled();
        });

        it('confirms with a snackbar when setPropertyValue succeeds', async () => {
            const hub = makeHub();
            hub.setPropertyValue.mockResolvedValue({isSuccess: true});
            const {model, dialog, messages} = makeModel(hub);
            model.activeProcess = proc('p-1', 'Worker');

            await model.setPropertyValue({getPropertyPath: () => 'Config.Timeout'} as any, '15');

            expect(messages.add).toHaveBeenCalledWith(expect.objectContaining({ detail: 'Property set!' }));
            expect(dialog.open).not.toHaveBeenCalled();
        });

        // D4: the agent deduplicates on the request id, so a retry of an edit whose outcome the
        // operator never saw (the call threw) must carry the id of the attempt it repeats.
        describe('request ids', () => {
            const prop = {getPropertyPath: () => 'Config.Timeout'} as any;
            const sentIds = (hub: ReturnType<typeof makeHub>) =>
                hub.setPropertyValue.mock.calls.map((call: any[]) => call[0].requestId);

            it('reuses the id when the previous attempt threw and the edit is repeated', async () => {
                const hub = makeHub();
                hub.setPropertyValue.mockRejectedValueOnce(new Error('timed out')).mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');

                const [first, second] = sentIds(hub);
                expect(first).toBeTruthy();
                expect(second).toBe(first);
            });

            it('reuses the id when the service answers that the outcome is unknown', async () => {
                const hub = makeHub();
                hub.setPropertyValue
                    .mockResolvedValueOnce({isSuccess: false, errorMessage: 'The agent did not answer', outcomeUnknown: true})
                    .mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');

                const [first, second] = sentIds(hub);
                expect(first).toBeTruthy();
                expect(second).toBe(first);
            });

            it('keeps each property edit\'s unresolved id apart when another edit succeeds in between', async () => {
                const hub = makeHub();
                const other = {getPropertyPath: () => 'Config.Other'} as any;
                hub.setPropertyValue
                    .mockRejectedValueOnce(new Error('timed out'))
                    .mockResolvedValueOnce({isSuccess: true})
                    .mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(other, '1');
                await model.setPropertyValue(prop, '15');

                const [firstEdit, , retry] = sentIds(hub);
                expect(retry).toBe(firstEdit);
            });

            it('keeps each property edit\'s unresolved id apart when two edits both time out', async () => {
                const hub = makeHub();
                const other = {getPropertyPath: () => 'Config.Other'} as any;
                hub.setPropertyValue.mockRejectedValueOnce(new Error('a')).mockRejectedValueOnce(new Error('b'))
                    .mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(other, '1');
                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(other, '1');

                const [firstEdit, secondEdit, retryFirst, retrySecond] = sentIds(hub);
                expect(retryFirst).toBe(firstEdit);
                expect(retrySecond).toBe(secondEdit);
            });

            it('mints a new id for a repeated edit after another edit of the same property was answered', async () => {
                const hub = makeHub();
                hub.setPropertyValue
                    .mockRejectedValueOnce(new Error('timed out'))
                    .mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '30');
                await model.setPropertyValue(prop, '15');

                const [first, , third] = sentIds(hub);
                expect(third).not.toBe(first);
            });

            it('keeps the id across a refusal that never reached the agent', async () => {
                const hub = makeHub();
                hub.setPropertyValue
                    .mockRejectedValueOnce(new Error('timed out'))
                    .mockResolvedValueOnce({isSuccess: false, errorMessage: 'Process p-1 is not connected', notSent: true})
                    .mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');

                const ids = sentIds(hub);
                expect(ids[1]).toBe(ids[0]);
                expect(ids[2]).toBe(ids[0]);
            });

            it('mints a new id when the edit is made after the same target was retired by another value', async () => {
                const hub = makeHub();
                hub.setPropertyValue.mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');

                const [first, second] = sentIds(hub);
                expect(second).not.toBe(first);
            });

            it('mints a new id once an attempt has produced an answer', async () => {
                const hub = makeHub();
                hub.setPropertyValue.mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '15');

                const [first, second] = sentIds(hub);
                expect(second).toBeTruthy();
                expect(second).not.toBe(first);
            });

            it('mints a new id when the operator changes the value after a failed attempt', async () => {
                const hub = makeHub();
                hub.setPropertyValue.mockRejectedValueOnce(new Error('timed out')).mockResolvedValue({isSuccess: true});
                const {model} = makeModel(hub);
                model.activeProcess = proc('p-1', 'Worker');

                await model.setPropertyValue(prop, '15');
                await model.setPropertyValue(prop, '30');

                const [first, second] = sentIds(hub);
                expect(second).not.toBe(first);
            });
        });

        it('asks the hub to delete a process', async () => {
            const {model, hub} = makeModel();

            await model.deleteProcess(proc('p-1', 'Worker'));

            expect(hub.removeProcess).toHaveBeenCalledWith('p-1');
        });

        it('shows an error dialog when deleting a process fails', async () => {
            const hub = makeHub();
            hub.removeProcess.mockRejectedValue(new Error('nope'));
            const {model, dialog} = makeModel(hub);

            await model.deleteProcess(proc('p-1', 'Worker'));

            expect(dialog.open).toHaveBeenCalled();
        });
    });

    describe('severity polling', () => {
        it('polls every category for severity decay once started', async () => {
            jest.useFakeTimers();
            try {
                const {model} = makeModel();
                const cat = {checkEventSeverityLevels: jest.fn()};
                model.categories = [cat as any];

                await model.start();
                jest.advanceTimersByTime(1_000);

                expect(cat.checkEventSeverityLevels).toHaveBeenCalled();
                model.severityCheckSubscription?.unsubscribe();
            } finally {
                jest.useRealTimers();
            }
        });
    });
});
