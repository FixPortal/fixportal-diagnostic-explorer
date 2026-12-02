import * as fs from 'fs';
import * as path from 'path';

/**
 * The SPA names hub methods by string literal; the .NET side pins the same names from the same
 * file (WebHubContractTests). A rename on either side therefore has to touch the contract and is
 * caught by whichever side did not follow it (F1).
 */
const root = path.resolve(__dirname, '../../../../');
const contract = JSON.parse(fs.readFileSync(path.join(root, 'contracts', 'web-hub-contract.json'), 'utf8')) as {
    serverMethods: string[];
    serverMethodsNotInvokedBySpa: string[];
    clientCallbacks: string[];
};

function sourceFiles(dir: string): string[] {
    return fs.readdirSync(dir, {withFileTypes: true}).flatMap(entry => {
        const full = path.join(dir, entry.name);
        if (entry.isDirectory()) return sourceFiles(full);
        return entry.name.endsWith('.ts') && !entry.name.endsWith('.spec.ts') ? [full] : [];
    });
}

function literalsMatching(pattern: RegExp): string[] {
    const found = new Set<string>();
    for (const file of sourceFiles(path.resolve(__dirname, '..'))) {
        // Comments are not calls.
        const code = fs.readFileSync(file, 'utf8').replace(/\/\*[\s\S]*?\*\/|(^|[^:])\/\/.*$/gm, '$1');
        for (const match of code.matchAll(pattern)) found.add(match[1]);
    }
    return [...found].sort();
}

describe('web hub contract', () => {
    it('invokes exactly the contract methods the SPA is meant to use', () => {
        const invoked = literalsMatching(/\.invoke(?:<[^>]*>)?\(\s*[`'"](\w+)[`'"]/g);

        const expected = contract.serverMethods.filter(name => !contract.serverMethodsNotInvokedBySpa.includes(name));
        expect(invoked).toEqual([...expected].sort());
    });

    it('registers exactly the push callbacks in the contract', () => {
        const registered = literalsMatching(/\.on\(\s*[`'"](\w+)[`'"]/g);

        expect(registered).toEqual([...contract.clientCallbacks].sort());
    });
});
