// Runs in the browser and reports every result as a request to /report, which the server writes to its log.
// ?run=NAME&want=h3|h2|http/1.1&part=checks|speed&only=REGULAR-EXPRESSION
const query = new URLSearchParams(location.search);
const run = query.get("run") ?? "manual", want = query.get("want") ?? "", part = query.get("part") ?? "checks";
const out = document.getElementById("out");
const sleep = ms => new Promise(done => setTimeout(done, ms));
const median = list => list.toSorted((a, b) => a - b)[list.length >> 1];
const only = new RegExp(query.get("only") ?? "");
let failed = 0;
performance.setResourceTimingBufferSize(100000);

async function report(name, ok, detail) {
    failed += ok ? 0 : 1;
    out.textContent += `${ok ? "ok  " : "FAIL"} ${name}: ${detail}\n`;
    const line = new URLSearchParams({ run, name, ok: ok ? 1 : 0, detail: String(detail).slice(0, 600) });
    for (let i = 0; i < 5; i++) {
        try { if ((await fetch("/report?" + line, { cache: "no-store" })).ok) return; } catch { }
        await sleep(300);
    }
}

async function check(name, work) {
    if (!only.test(name) && name !== "protocol") return;
    const start = performance.now();
    try {
        const detail = await Promise.race([work(), sleep(90000).then(() => { throw new Error("no end after 90 s"); })]);
        await report(name, true, `${detail ?? ""} (${Math.round(performance.now() - start)} ms)`);
    } catch (e) {
        await report(name, false, `${e} (${Math.round(performance.now() - start)} ms)`);
    }
}

function expect(value, wanted, what) {
    if (value !== wanted) throw new Error(`${what}: ${value} and not ${wanted}`);
}

const hex = buffer => Array.from(new Uint8Array(buffer), b => b.toString(16).padStart(2, "0")).join("");
const sha256 = async buffer => hex(await crypto.subtle.digest("SHA-256", buffer));
const text = async (url, options) => { const r = await fetch(url, { cache: "no-store", ...options }); expect(r.status, 200, url); return r.text(); };

/** The protocol that the browser says it used for a new request. */
async function protocolNow() {
    const url = new URL("/small/1.txt?" + Math.random(), location.href).href;
    await text(url);
    for (let i = 0; i < 40; i++) {
        const entry = performance.getEntriesByName(url).at(-1);
        if (entry) return entry.nextHopProtocol;
        await sleep(25);
    }
    return "unknown";
}

async function reachProtocol() {
    const seen = [performance.getEntriesByType("navigation")[0].nextHopProtocol];
    // HTTP/3 comes after a response over TCP has offered it, when the browser likes.
    for (let i = 0; i < 40; i++) {
        const now = await protocolNow();
        if (now !== seen.at(-1)) seen.push(now);
        if (now === want) return seen.join(" -> ");
        await sleep(250);
    }
    throw new Error("only " + seen.join(" -> "));
}

const random = size => {
    const data = new Uint8Array(size);
    for (let i = 0; i < size; i += 65536) crypto.getRandomValues(data.subarray(i, Math.min(i + 65536, size)));
    return data;
};

async function checks() {
    await check("protocol", reachProtocol);

    await check("stylesheet", async () => expect(getComputedStyle(out).letterSpacing, "1px", "style"));

    await check("300 files at once", async () => {
        const all = await Promise.all(Array.from({ length: 300 }, (_, i) => text(`/small/${i}.txt?a`)));
        all.forEach((body, i) => expect(body, `${i}\n`.repeat(i + 1), `file ${i}`));
    });

    await check("100 images", () => Promise.all(Array.from({ length: 100 }, (_, i) => new Promise((done, fail) => {
        const image = new Image();
        image.onload = () => image.naturalWidth === 10 + i ? done() : fail(new Error(`image ${i} is ${image.naturalWidth} wide`));
        image.onerror = () => fail(new Error(`image ${i}`));
        image.src = `/image/${i}.svg`;
    }))).then(() => ""));

    let big;
    await check("50 MB download", async () => {
        big = await (await fetch("/big.bin", { cache: "no-store" })).arrayBuffer();
        expect(await sha256(big), (await text("/big.sha")).trim(), "SHA-256");
    });

    await check("ranges", async () => {
        for (const [from, to] of [[0, 0], [1000, 1999], [40000000, 41000000], [big.byteLength - 5, big.byteLength - 1]]) {
            const r = await fetch("/big.bin", { cache: "no-store", headers: { Range: `bytes=${from}-${to}` } });
            expect(r.status, 206, "status");
            expect(await sha256(await r.arrayBuffer()), await sha256(big.slice(from, to + 1)), `bytes ${from} to ${to}`);
        }
    });

    await check("compressed text", async () => {
        const url = new URL("/words.txt?" + Math.random(), location.href).href;
        const body = await text(url);
        expect(await sha256(new TextEncoder().encode(body)), (await text("/words.sha")).trim(), "SHA-256");
        await sleep(200);
        const entry = performance.getEntriesByName(url).at(-1);
        expect(entry.encodedBodySize < entry.decodedBodySize / 2, true, "smaller");
        return `${entry.encodedBodySize} of ${entry.decodedBodySize} bytes`;
    });

    await check("kept copy is checked", async () => {
        const url = new URL("/words.sha?kept", location.href).href;
        const first = await (await fetch(url, { cache: "reload" })).text();
        expect(await (await fetch(url, { cache: "no-cache" })).text(), first, "body");
        await sleep(200);
        const sizes = performance.getEntriesByName(url).map(e => e.transferSize);
        return `transferred ${sizes.join(", ")} bytes`;
    });

    await check("20 MB upload", async () => {
        const data = random(20 << 20);
        expect(await text("/upload", { method: "POST", body: data }), await sha256(data), "SHA-256");
    });

    await check("10 uploads at once", () => Promise.all(Array.from({ length: 10 }, async (_, i) => {
        const data = random(300000 + i);
        expect(await text("/upload", { method: "POST", body: data }), await sha256(data), "SHA-256");
    })).then(() => ""));

    await check("cookies and headers", async () => {
        await fetch("/cookie", { cache: "no-store" });
        expect(await text("/show", { headers: { "X-Test": "a, b" } }), "cookie=one two=2 header=a, b", "echo");
    });

    await check("redirect, 404, HEAD", async () => {
        const moved = await fetch("/moved", { cache: "no-store" });
        expect(moved.redirected && await moved.text(), "2\n2\n2\n", "redirect");
        expect((await fetch("/missing", { cache: "no-store" })).status, 404, "status");
        const head = await fetch("/big.bin", { method: "HEAD", cache: "no-store" });
        expect(head.headers.get("content-length"), String(big.byteLength), "length");
    });

    await check("40 downloads given up", async () => {
        await Promise.all(Array.from({ length: 40 }, async (_, i) => {
            const stop = new AbortController();
            const r = await fetch("/big.bin?" + i, { cache: "no-store", signal: stop.signal });
            await r.body.getReader().read();
            stop.abort();
        }));
        for (let i = 0; i < 20; i++) expect(await text(`/small/${i}.txt?b`), `${i}\n`.repeat(i + 1), "after that");
        return protocolNow();
    });

    await check("slow reader", async () => {
        const reader = (await fetch("/big.bin?slow", { cache: "no-store" })).body.getReader();
        let size = 0;
        for (let n = 0; ; n++) {
            const { done, value } = await reader.read();
            if (done) break;
            size += value.length;
            if (n < 10) await sleep(200);
        }
        expect(size, 50000000, "size");
    });

    await check("events arrive one by one", () => new Promise((done, fail) => {
        const events = new EventSource("/events"), times = [];
        events.onerror = () => { events.close(); fail(new Error(`error after ${times.length}`)); };
        events.onmessage = () => {
            times.push(performance.now());
            if (times.length < 5) return;
            events.close();
            const spread = times[4] - times[0];
            spread > 500 ? done(`over ${Math.round(spread)} ms`) : fail(new Error(`all within ${Math.round(spread)} ms`));
        };
    }));

    await check("WebSocket", () => new Promise((done, fail) => {
        const socket = new WebSocket(`wss://${location.host}/socket`), big = random(1 << 20);
        let next = 0;
        socket.binaryType = "arraybuffer";
        socket.onerror = () => fail(new Error("error after " + next));
        socket.onopen = () => { for (let i = 0; i < 100; i++) socket.send("message " + i); socket.send(big); };
        socket.onmessage = async e => {
            if (next < 100) {
                if (e.data !== "message " + next++) fail(new Error("order"));
            } else {
                const same = await sha256(e.data) === await sha256(big);
                socket.close();
                same ? done("100 messages and 1 MB") : fail(new Error("1 MB differs"));
            }
        };
    }));

    // Longer than keepalive_timeout, so the server has closed the connection.
    await check("after a pause", async () => {
        for (let i = 0; i < 3; i++) { await sleep(7000); expect(await text("/small/3.txt?c"), "3\n3\n3\n3\n", "body"); }
        return protocolNow();
    });

    // Reloads of the server fall into this time when the caller makes them.
    await check("10 s without a failed request", async () => {
        const end = performance.now() + 10000;
        let count = 0;
        await Promise.all(Array.from({ length: 8 }, async (_, w) => {
            while (performance.now() < end) { const i = (w * 31 + count) % 300; expect(await text(`/small/${i}.txt?d`), `${i}\n`.repeat(i + 1), "body"); count++; await sleep(5); }
        }));
        return `${count} requests, ${await protocolNow()}`;
    });
}

async function speed() {
    await check("protocol", reachProtocol);
    await text("/small/1.txt");
    await check("one request, ms", async () => {
        const times = [];
        for (let i = 0; i < 300; i++) { const t = performance.now(); await text("/1k.bin?" + i); times.push(performance.now() - t); }
        return `median ${median(times).toFixed(2)} p95 ${times.toSorted((a, b) => a - b)[285].toFixed(2)}`;
    });
    await check("300 files at once, ms", async () => {
        const times = [];
        for (let n = 0; n < 10; n++) {
            const t = performance.now();
            await Promise.all(Array.from({ length: 300 }, (_, i) => text(`/small/${i}.txt?s${n}`)));
            times.push(performance.now() - t);
        }
        return `median ${median(times).toFixed(1)}`;
    });
    await check("50 MB, MB/s", async () => {
        const rates = [];
        for (let i = 0; i < 6; i++) {
            const t = performance.now();
            const size = (await (await fetch("/big.bin?s" + i, { cache: "no-store" })).arrayBuffer()).byteLength;
            rates.push(size / 1000 / (performance.now() - t));
        }
        return `median ${median(rates).toFixed(0)}`;
    });
}

// A new Chrome changes how it checks certificates after the start, on a busy machine more than 4 s later, and drops all requests then.
await sleep(8000);
await (part === "speed" ? speed() : checks());
await report("done", failed === 0, `${failed} failed; ${navigator.userAgent}`);
window.close();
