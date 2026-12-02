/**
 * @jest-environment-options {"url": "https://diagnostics.example/"}
 */
import * as signalR from '@microsoft/signalr';
import {DiagHubService} from './diag-hub.service';

// jsdom reports http: by default, which leaves the Secure branch of the cookie unreachable; this
// file runs the same service under an https origin (A2).
describe('DiagHubService over https', () => {
    afterEach(() => jest.restoreAllMocks());

    it('marks the browser auth cookie Secure', async () => {
        const writes: string[] = [];
        const jar = Object.getOwnPropertyDescriptor(Document.prototype, 'cookie')!;
        Object.defineProperty(document, 'cookie', {
            configurable: true,
            get: () => jar.get!.call(document),
            set: (value: string) => {
                writes.push(value);
                jar.set!.call(document, value);
            },
        });
        const connection = {
            start: jest.fn().mockResolvedValue(undefined),
            invoke: jest.fn(),
            onreconnecting: jest.fn(),
            onclose: jest.fn(),
        };
        const withUrl = jest.fn().mockReturnThis();
        jest.spyOn(signalR, 'HubConnectionBuilder').mockImplementation(
            () => ({withUrl, build: jest.fn().mockReturnValue(connection)}) as any,
        );
        const service = new DiagHubService('/diagnostics', 'secret');

        try {
            await service.connect();
        } finally {
            delete (document as any).cookie;
        }

        expect(window.location.protocol).toBe('https:');
        expect(writes[0]).toBe('Diag-Hub-Auth=secret; path=/; max-age=60; SameSite=Strict; Secure');
    });
});
