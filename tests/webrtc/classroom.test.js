// Tests for the classroom page (CourseGuard/CourseGuard/Frontend/WebRTC/classroom.js).
// Each scenario runs the page in a fake WebView with a fake RTCPeerConnection that chains its
// operations like Chrome does, and fake signaling that delivers messages the way
// relay-signaling.js does (without waiting for the previous one).
// Usage: node tests/webrtc/classroom.test.js [path to classroom.js]
const fs = require("fs");
const path = require("path");
const vm = require("vm");

const file = process.argv[2] || path.join(__dirname, "../../CourseGuard/CourseGuard/Frontend/WebRTC/classroom.js");
const source = fs.readFileSync(file, "utf8");
const delay = (ms) => new Promise((r) => setTimeout(r, ms));

// Any DOM access returns a stub that accepts everything.
function stub() {
    const fn = function () { return stub(); };
    return new Proxy(fn, {
        get(_, prop) {
            if (prop === Symbol.toPrimitive) return () => "";
            if (prop === "length") return 0;
            if (prop === Symbol.iterator) return function* () { };
            if (prop === "then") return undefined;
            return stub();
        },
        set() { return true; },
        apply() { return stub(); }
    });
}

// Minimal DOM for the layout code, with the media behaviour the page depends on: a video element
// starts playing when a source is assigned (autoplay), is paused when it is taken out of the page,
// and is not restarted by putting it back. Moving it straight from one parent to another keeps it
// playing, like a synchronous appendChild does in the browser.
class FakeElement {
    constructor(tagName, connected = false) {
        this.tagName = tagName.toUpperCase();
        this.children = [];
        this.parentElement = null;
        this.root = connected;
        this.className = "";
        this.dataset = {};
        this.textContent = "";
        this.listeners = {};
        const classes = new Set();
        this.classList = {
            toggle: (name, force) => { const on = force === undefined ? !classes.has(name) : !!force; on ? classes.add(name) : classes.delete(name); return on; },
            contains: (name) => classes.has(name),
            add: (name) => classes.add(name),
            remove: (name) => classes.delete(name)
        };
        if (this.tagName === "VIDEO" || this.tagName === "AUDIO") {
            this.paused = true;
            this.autoplay = false;
            this._src = null;
        }
    }
    get isConnected() { let node = this; while (node.parentElement) node = node.parentElement; return node.root; }
    get srcObject() { return this._src; }
    set srcObject(value) { this._src = value; this.paused = !(value && this.autoplay); }
    addEventListener(type, handler) { this.listeners[type] = handler; }
    setAttribute() { }
    click() { this.listeners.click?.({ stopPropagation() { } }); }
    play() { this.paused = false; return Promise.resolve(); }
    pause() { this.paused = true; }
    append(...nodes) { for (const node of nodes) this.appendChild(node); }
    appendChild(node) {
        if (node.parentElement) node.parentElement.children.splice(node.parentElement.children.indexOf(node), 1);
        node.parentElement = this;
        this.children.push(node);
        return node;
    }
    remove() {
        const wasConnected = this.isConnected;
        if (this.parentElement) this.parentElement.children.splice(this.parentElement.children.indexOf(this), 1);
        this.parentElement = null;
        if (wasConnected) for (const node of this.descendants()) if (node.tagName === "VIDEO") node.paused = true;
    }
    *descendants() { for (const child of this.children) { yield child; yield* child.descendants(); } }
    querySelector(selector) {
        for (const node of this.descendants()) {
            if (selector.startsWith(".") ? node.className.split(" ").includes(selector.slice(1)) : node.tagName === selector.toUpperCase()) return node;
        }
        return null;
    }
}

function fakeDocument() {
    const roots = {
        mediaCanvas: new FakeElement("div", true),
        mainStage: new FakeElement("div", true),
        filmstrip: new FakeElement("div", true),
        resumeAudio: new FakeElement("button", true),
        btnDockChat: new FakeElement("button", true)
    };
    roots.resumeAudio.hidden = true;
    const body = new FakeElement("body", true);
    let allowAudio = true;
    const created = [];
    const doc = {
        body,
        setAudioAllowed: (value) => { allowAudio = value; },
        getElementById: (id) => roots[id] || null,
        createElement: (tag) => {
            const element = new FakeElement(tag);
            if (tag === "audio") {
                element.play = () => {
                    if (!allowAudio) {
                        element.paused = true;
                        return Promise.reject(new Error("Playback requires a click"));
                    }
                    return FakeElement.prototype.play.call(element);
                };
            }
            created.push(element);
            return element;
        },
        createElementNS: (_ns, tag) => new FakeElement(tag),
        roots,
        tile: (key) => [...created].reverse().find((e) => e.tagName === "ARTICLE" && e.dataset.peerId === key) || null
    };
    return new Proxy(doc, { get: (target, prop) => (prop in target ? target[prop] : stub()) });
}

function fakeStream(id, tracks = []) {
    return { id, getTracks: () => tracks, getAudioTracks: () => tracks.filter((t) => t.kind === "audio"), getVideoTracks: () => tracks.filter((t) => t.kind === "video") };
}

class FakePeer {
    constructor() {
        this.signalingState = "stable";
        this.remoteDescription = null;
        this.localDescription = null;
        this.connectionState = "new";
        this.added = 0;
        this.sentKinds = [];
        this.senders = new Map();
        this.iceRestarts = 0;
        this.transceivers = [];
        this.receivedTrackIds = new Set();
        this.remoteStreams = new Map();
        this.chain = Promise.resolve();
    }
    // Like Chrome: description and candidate operations run one after another per connection.
    op(fn) { const r = this.chain.then(fn); this.chain = r.catch(() => { }); return r; }
    addTrack(track) {
        this.sentKinds.push(track.kind);
        const sender = {
            track,
            async replaceTrack(next) { this.track = next; },
            getParameters() { return { encodings: [{}] }; },
            async setParameters(parameters) { this.parameters = parameters; }
        };
        this.senders.set(track.kind, sender);
        return sender;
    }
    restartIce() { this.iceRestarts++; }
    changeConnectionState(value) {
        this.connectionState = value;
        this.onconnectionstatechange?.();
    }
    addTransceiver(kind, init) {
        const sender = { track: null, async replaceTrack(next) { this.track = next; } };
        const transceiver = { kind, direction: init?.direction || "sendrecv", sender, receiver: { track: { kind } } };
        this.transceivers.push(transceiver);
        return transceiver;
    }
    getTransceivers() { return this.transceivers; }
    setRemoteDescription(desc) { return this.op(() => this._srd(desc)); }
    async _srd(desc) {
        await delay(15);
        if (desc.sdp === "unusable-sdp") throw new Error("Test: remote description failed");
        this.remoteDescription = desc;
        this.signalingState = desc.type === "offer" ? "have-remote-offer" : "stable";
        // A description may list the sender's tracks ({ id, kind, stream }); like the browser,
        // fire ontrack once for each new one, in a stream with the sender's stream id.
        for (const track of desc.tracks || []) {
            if (this.receivedTrackIds.has(track.id)) continue;
            this.receivedTrackIds.add(track.id);
            if (!this.remoteStreams.has(track.stream)) this.remoteStreams.set(track.stream, fakeStream(track.stream));
            this.ontrack?.({ track: { id: track.id, kind: track.kind }, streams: [this.remoteStreams.get(track.stream)] });
        }
    }
    setLocalDescription(desc) { return this.op(() => this._sld(desc)); }
    async _sld(desc) {
        await delay(5);
        if (desc.type === "rollback") {
            this.remoteDescription = null;
            this.signalingState = "stable";
            return;
        }
        this.localDescription = desc;
        this.signalingState = desc.type === "offer" ? "have-local-offer" : "stable";
    }
    createAnswer() { return this.op(async () => { await delay(10); return { type: "answer", sdp: "a" }; }); }
    createOffer() { return this.op(async () => { await delay(10); return { type: "offer", sdp: "o" }; }); }
    addIceCandidate() { return this.op(() => this._aic()); }
    async _aic() {
        await delay(2);
        if (!this.remoteDescription) {
            throw new Error("Failed to execute 'addIceCandidate' on 'RTCPeerConnection': The remote description was null");
        }
        this.added++;
    }
    close() { }
}

// Loads a fresh copy of the page. devices: which kinds getUserMedia can provide. extraConfig is
// merged into the config the native host injects (for example the pre-join mic/camera choice).
async function loadClassroom(role, devices, extraConfig = {}) {
    const events = [];
    const peers = [];
    const sent = [];
    const localTracks = [];
    const requestedMedia = [];
    let handler = null;
    const document = fakeDocument();
    class FakeSignaling {
        onSignal(h) { handler = h; }
        onReconnected() { }
        onTerminated() { }
        async start() { }
        async send(type, payload, receiverId) { sent.push({ type, payload, receiverId }); }
        async stop() { }
    }
    const sandbox = {
        console, setTimeout: (fn, ms) => setTimeout(fn, (ms === 2500 || ms === 12000 || (extraConfig._fastRelayFallback && ms === 6000)) ? 60 : ms), clearTimeout, Promise,
        document,
        navigator: {
            mediaDevices: {
                getUserMedia: async (constraints) => {
                    requestedMedia.push(constraints);
                    const kind = constraints.audio ? "audio" : "video";
                    if (!devices.includes(kind)) throw new Error("Requested device not found");
                    const track = { kind, enabled: true, readyState: "live", stop() { this.readyState = "ended"; } };
                    localTracks.push(track);
                    return {
                        getVideoTracks: () => kind === "video" ? [track] : [],
                        getAudioTracks: () => kind === "audio" ? [track] : [],
                        getTracks: () => [track]
                    };
                }
            }
        },
        MediaStream: class {
            constructor(tracks) { this.t = [...(tracks || [])]; this.id = "local-" + Math.random().toString(16).slice(2); }
            addTrack(t) { this.t.push(t); }
            removeTrack(t) { this.t = this.t.filter(track => track !== t); }
            getTracks() { return this.t; }
            getAudioTracks() { return this.t.filter((t) => t.kind === "audio"); }
            getVideoTracks() { return this.t.filter((t) => t.kind === "video"); }
        },
        RTCPeerConnection: class extends FakePeer { constructor() { super(); peers.push(this); } },
        RTCSessionDescription: class { constructor(d) { Object.assign(this, d); } },
        RTCIceCandidate: class { constructor(c) { Object.assign(this, c); } }
    };
    sandbox.window = sandbox;
    sandbox.addEventListener = () => { };
    sandbox.chrome = { webview: { postMessage: (m) => events.push(m) } };
    sandbox.CourseGuardRelaySignaling = FakeSignaling;
    sandbox.__COURSEGUARD_WEBRTC_CONFIG__ = {
        sessionId: 1, roomId: "r", role, relayWsUrl: "ws://x",
        userId: role === "teacher" ? "1" : "2",
        displayName: role,
        ...extraConfig
    };
    vm.createContext(sandbox);
    vm.runInContext(source, sandbox, { filename: "classroom.js" });
    await sandbox.CourseGuardWebRtcClassroom.start();
    return {
        events,
        peers,
        sent,
        localTracks,
        requestedMedia,
        document,
        api: sandbox.CourseGuardWebRtcClassroom,
        deliver: (row) => handler(row),
        errors: () => events.filter(e => e.event === "error" || (e.type === "webrtc-state" && e.state === "failed"))
    };
}

const fromTeacher = (type, payload) => ({ id: Math.random().toString(16), sender_id: "1", sender_role: "teacher", sender_name: "T", signal_type: type, payload });
const fromStudent = (type, payload) => ({ id: Math.random().toString(16), sender_id: "2", sender_role: "student", sender_name: "S", signal_type: type, payload });

let failed = 0;
function check(ok, name, detail = "") {
    console.log(`${ok ? "PASS" : "FAIL"} ${name}${detail ? ` (${detail})` : ""}`);
    if (!ok) failed++;
}

async function overlappingOffersAndCandidates() {
    const page = await loadClassroom("student", ["audio", "video"]);
    // Burst, not awaited: exactly how the relay client dispatches.
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1" }));
    page.deliver(fromTeacher("ice-candidate", { candidate: "c1", sdpMid: "0", sdpMLineIndex: 0 }));
    // The repeated offer lands after the first one is applied but before it is answered.
    await delay(20);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o2" }));
    for (let i = 2; i <= 6; i++) page.deliver(fromTeacher("ice-candidate", { candidate: "c" + i, sdpMid: "0", sdpMLineIndex: 0 }));
    await delay(600);

    const errors = page.errors();
    const peer = page.peers[0];
    check(errors.length === 0 && peer?.added === 6 && peer.signalingState === "stable" && !!peer.remoteDescription,
        "classroom: overlapping offers and ICE candidates are applied in order without errors",
        `errors=${errors.length}${errors.length ? ` "${errors[0].reason}"` : ""}, candidates=${peer?.added}/6, state=${peer?.signalingState}`);
}

async function teacherOfferKinds(devices) {
    const page = await loadClassroom("teacher", devices);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(100);
    const peer = page.peers[0];
    const offered = new Set([...(peer?.sentKinds || []), ...(peer?.transceivers || []).map((t) => t.kind)]);
    return { peer, offered };
}

async function teacherWithoutMicrophoneStillReceivesAudio() {
    const { peer, offered } = await teacherOfferKinds(["video"]);
    check(!!peer && offered.has("audio") && offered.has("video")
        && peer.transceivers.some((t) => t.kind === "audio" && t.direction === "sendrecv")
        && !peer.transceivers.some((t) => t.kind === "video"),
        "classroom: a teacher without a microphone still offers an audio section to receive the student",
        `offered=${[...offered].join(",") || "none"}`);
}

async function teacherWithoutDevicesStillReceivesBoth() {
    const { peer, offered } = await teacherOfferKinds([]);
    check(!!peer && offered.has("audio") && offered.has("video")
        && peer.transceivers.some(t => t.kind === "video" && t.direction === "sendrecv"),
        "classroom: a teacher without microphone and camera still receives the student's audio and video",
        `offered=${[...offered].join(",") || "none"}`);
}

async function studentAddsNoExtraTransceivers() {
    const page = await loadClassroom("student", ["video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1" }));
    await delay(100);
    const peer = page.peers[0];
    check(!!peer && peer.transceivers.length === 0 && peer.sentKinds.join() === "video",
        "classroom: the answering student only sends the devices it has",
        `transceivers=${peer?.transceivers.length}`);
}

const camera = [{ id: "cam", kind: "video", stream: "teacher-camera" }, { id: "mic", kind: "audio", stream: "teacher-camera" }];
const screen = { id: "scr", kind: "video", stream: "teacher-screen-1" };
const playing = (tile) => !!tile && tile.isConnected && !tile.querySelector("video").paused;
const shownIn = (page, tile) => tile?.parentElement === page.document.roots.mainStage ? "stage" : tile?.parentElement === page.document.roots.filmstrip ? "strip" : "none";

async function remoteAudioSurvivesLayoutAndRecoversAfterBlockedPlayback() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.document.setAudioAllowed(false);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: camera }));
    await delay(100);

    const retry = page.document.roots.resumeAudio;
    const audio = page.document.body.querySelector("audio");
    const video = page.document.tile("1")?.querySelector("video");
    check(audio?.srcObject.getAudioTracks().length === 1 && audio.paused && !retry.hidden && video?.muted,
        "classroom: a student gets a separate audio output and can retry blocked playback");

    page.document.setAudioAllowed(true);
    retry.click();
    await delay(5);
    page.api.togglePin("2");
    check(!audio?.paused && audio?.isConnected && retry.hidden && page.document.body.querySelector("audio") === audio,
        "classroom: retry plays the same audio output and pinning does not detach it");

    page.deliver({
        ...fromStudent("offer", { type: "offer", sdp: "student-offer",
            tracks: [{ id: "student-mic", kind: "audio", stream: "student-media" }] }),
        sender_id: "0"
    });
    await delay(100);
    const outputs = page.document.body.children.filter(element => element.tagName === "AUDIO");
    check(outputs.length === 2 && outputs.every(output => !output.paused)
        && outputs.some(output => output.srcObject.getAudioTracks()[0].id === "student-mic"),
        "classroom: a student can receive the teacher and a second student at the same time");

    await page.api.cleanup();
    check(outputs.every(output => !output.isConnected && !output.srcObject) && retry.hidden,
        "classroom: leaving releases the audio output");
}

async function microphoneCanBeRecoveredWhileConnected() {
    const devices = ["video"];
    const page = await loadClassroom("teacher", devices);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(100);
    const sender = page.peers[0]?.transceivers.find(item => item.kind === "audio")?.sender;
    await page.api.setMicEnabled(true);
    const missing = page.events.filter(event => event.event === "mic-state").at(-1);
    check(missing?.enabled === false && missing.unavailable === true && sender?.track === null,
        "classroom: the mic stays off when the device cannot be opened");

    devices.push("audio");
    await page.api.setMicEnabled(true);
    const recovered = page.events.filter(event => event.event === "mic-state").at(-1);
    check(recovered?.enabled === true && sender?.track?.kind === "audio" && sender.track.enabled,
        "classroom: a newly available mic is attached to the existing peer");

    await page.api.setMicEnabled(false);
    check(sender?.track?.enabled === false,
        "classroom: muting stops sending microphone audio");
}

async function screenShareRoundTripKeepsTeacherLive() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: camera }));
    await delay(100);
    const teacher = () => page.document.tile("1");
    const screenTile = () => page.document.tile("teacher-screen");
    const before = playing(teacher());

    // Start: the state message comes first, then the renegotiation that adds the screen track.
    page.deliver(fromTeacher("screen-share-state", { sharing: true, ownerId: "1", streamId: "teacher-screen-1" }));
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o2", tracks: [...camera, screen] }));
    await delay(100);
    const sharing = { screen: playing(screenTile()) && screenTile().querySelector("video").srcObject?.id === "teacher-screen-1", teacher: playing(teacher()), at: shownIn(page, teacher()) };

    page.deliver(fromTeacher("screen-share-state", { sharing: false }));
    await delay(50);
    const stopped = { teacher: playing(teacher()), at: shownIn(page, teacher()), screenGone: !screenTile()?.isConnected };

    // Second share reuses the sender (replaceTrack): no new offer, the old remote track resumes.
    page.deliver(fromTeacher("screen-share-state", { sharing: true, ownerId: "1", streamId: "teacher-screen-2" }));
    await delay(50);
    const again = { screen: playing(screenTile()), teacher: playing(teacher()) };

    page.deliver(fromTeacher("screen-share-state", { sharing: false }));
    await delay(50);
    const end = playing(teacher());

    check(before && sharing.screen && sharing.teacher && sharing.at === "strip",
        "classroom: while the teacher shares, the student sees the live screen and still sees and hears the teacher",
        `screen=${sharing.screen}, teacherPlaying=${sharing.teacher}, teacherTile=${sharing.at}`);
    check(stopped.teacher && stopped.at === "stage" && stopped.screenGone,
        "classroom: after the teacher stops sharing, the teacher's camera and audio play again",
        `teacherPlaying=${stopped.teacher}, teacherTile=${stopped.at}`);
    check(again.screen && again.teacher && end,
        "classroom: a second screen share plays live instead of freezing on the last frame",
        `screenPlaying=${again.screen}, teacherPlaying=${again.teacher}, afterSecondStop=${end}`);
}

async function screenOfTeacherWithoutDevicesIsShownAsScreen() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: [] }));
    await delay(100);
    page.deliver(fromTeacher("screen-share-state", { sharing: true, ownerId: "1", streamId: "teacher-screen-1" }));
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o2", tracks: [screen] }));
    await delay(100);
    const screenTile = page.document.tile("teacher-screen");
    const teacherSource = page.document.tile("1")?.querySelector("video").srcObject?.id ?? "none";
    check(playing(screenTile) && screenTile.querySelector("video").srcObject?.id === "teacher-screen-1" && teacherSource === "none",
        "classroom: the screen of a teacher without camera and microphone is shown as the screen, not as the camera",
        `screenTile=${playing(screenTile)}, teacherTileSource=${teacherSource}`);
}

async function joinWithMicAndCameraOff() {
    const page = await loadClassroom("student", ["audio", "video"], { micEnabled: false, cameraEnabled: false });
    await delay(20);
    const live = page.localTracks.filter((t) => t.enabled).map((t) => t.kind);
    const reported = page.events.filter((e) => e.event === "local-media-state").pop();
    const announced = page.sent.filter((m) => m.type === "participant-join").pop()?.payload;
    check(live.length === 0 && reported && reported.mic === false && reported.camera === false && reported.hasMic && !reported.hasCamera
        && (!announced || (announced.m === 0 && announced.c === 0)),
        "classroom: joining with mic and camera off keeps both devices off and tells the native buttons",
        `liveTracks=${live.join(",") || "none"}, reported=${reported ? `mic=${reported.mic},camera=${reported.camera}` : "none"}, announced=${announced ? `m=${announced.m},c=${announced.c}` : "none"}`);
}

async function joinWithDefaultsTurnsDevicesOn() {
    const page = await loadClassroom("student", ["audio"]);
    await delay(20);
    const reported = page.events.filter((e) => e.event === "local-media-state").pop();
    check(page.localTracks.every((t) => t.enabled) && reported?.mic === true && reported?.camera === false && reported?.hasCamera === false,
        "classroom: without a choice the devices start on, and a missing camera is reported off",
        reported ? `mic=${reported.mic}, camera=${reported.camera}` : "no state");
}

async function cameraToggleReleasesAndReacquiresDevice() {
    const page = await loadClassroom("student", ["audio", "video"]);
    const original = page.localTracks.find(track => track.kind === "video");
    await page.api.setCameraEnabled(false);
    const off = page.events.filter(event => event.event === "camera-state").pop();
    await page.api.setCameraEnabled(true);
    const on = page.events.filter(event => event.event === "camera-state").pop();
    const videos = page.localTracks.filter(track => track.kind === "video");
    check(original.readyState === "ended" && off?.enabled === false && on?.enabled === true
        && videos.length === 2 && videos[1].readyState === "live",
        "classroom: camera off releases capture and camera on acquires a fresh track", "");
}

async function twoStudentsChooseSingleOfferer() {
    const first = await loadClassroom("student", ["audio"], { userId: "2" });
    const second = await loadClassroom("student", ["audio"], { userId: "3" });
    const presence = sender_id => ({ sender_id, sender_role: "student",
        signal_type: "participant-join", payload: { n: sender_id, m: 1, c: 0 } });
    await first.deliver(presence("3"));
    await second.deliver(presence("2"));
    check(first.sent.some(row => row.type === "offer") && !second.sent.some(row => row.type === "offer"),
        "classroom: two students can negotiate a connection with one offerer", "");
}

const groupStudent = (id, type, payload) => ({ ...fromStudent(type, payload), sender_id: String(id), sender_name: `Sinh viên ${id}` });
const presence = (id, camera) => groupStudent(id, "participant-join", { n: `Sinh viên ${id}`, c: camera ? 1 : 0, m: 1 });

async function fourPeopleOpenGalleryAndPreserveCameraState() {
    const page = await loadClassroom("student", ["audio", "video"]);
    await page.deliver(fromTeacher("offer", { type: "offer", sdp: "teacher", tracks: camera }));
    await Promise.all([page.deliver(presence(3, false)), page.deliver(presence(4, true))]);
    const stage = page.document.roots.mainStage;
    check(stage.dataset.columns === "2" && stage.children.length === 4 && page.document.roots.filmstrip.children.length === 0,
        "classroom: all four participants appear in a two-column gallery");
    await page.deliver(groupStudent(3, "answer", { type: "answer", sdp: "student" }));
    await page.deliver(groupStudent(3, "ice-candidate", { candidate: "network-candidate" }));
    check(page.document.tile("3").classList.contains("camera-off") && page.document.tile("4").classList.contains("video-waiting"),
        "classroom: a camera stays marked off through signaling and a missing stream shows a placeholder");
    await Promise.all([page.deliver(presence(4, true)), page.deliver(presence(4, true))]);
    check(page.sent.filter(row => row.type === "participant-join" && row.receiverId === "4").length === 1,
        "classroom: repeated presence only sends one targeted acknowledgement");
    await page.deliver(presence(5, true));
    await page.deliver(presence(6, false));
    check(stage.dataset.columns === "3" && stage.children.length === 6,
        "classroom: all six tiles fit the gallery without hiding participants");
    await page.api.cleanup();
}

async function fourthPeerFailureDoesNotResetClassroom() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    await Promise.all([page.deliver(presence(2, true)), page.deliver(presence(3, true)), page.deliver(presence(4, true))]);
    await page.deliver(groupStudent(2, "answer", { type: "answer", sdp: "answer-two", tracks: [
        { id: "two-camera", kind: "video", stream: "two-video" }
    ] }));
    await page.deliver(groupStudent(4, "answer", { type: "answer", sdp: "unusable-sdp" }));
    page.peers[0].changeConnectionState("connected");
    page.peers[2].changeConnectionState("failed");
    page.peers[2].changeConnectionState("failed");
    const otherVideo = page.document.tile("2").querySelector("video").srcObject;
    check(page.errors().length === 0 && page.document.roots.mainStage.children.length === 4
        && !!otherVideo,
        "classroom: a fourth peer's signaling error leaves the working class and all tiles in place",
        `errors=${page.errors().map(e => e.reason).join("|")}, tiles=${page.document.roots.mainStage.children.length}, video=${!!otherVideo}`);
    check(page.document.tile("4").classList.contains("video-interrupted"),
        "classroom: a failed peer shows which tile lost video");
    await page.deliver(groupStudent(4, "answer", { type: "answer", sdp: "accepted-answer" }));
    page.peers[2].changeConnectionState("disconnected");
    await delay(100);
    check(page.peers[2].iceRestarts === 1 && page.peers[0].iceRestarts === 0,
        "classroom: a stalled connection restarts only that pair");
    page.peers[2].changeConnectionState("connected");
    const cameraRequest = page.requestedMedia.find(item => item.video)?.video;
    check(!page.document.tile("4").classList.contains("video-interrupted")
        && cameraRequest?.width.ideal === 640 && cameraRequest?.frameRate.ideal === 15
        && page.peers[0].senders.get("video").parameters?.encodings[0].maxBitrate === 450_000,
        "classroom: the tile recovers and outgoing camera traffic is capped");
    await page.api.cleanup();
}

async function classroomRetriesLostHandshake() {
    const teacher = await loadClassroom("teacher", ["audio", "video"]);
    const student = await loadClassroom("student", ["audio", "video"]);
    await teacher.deliver(presence(2, true));
    const peer = teacher.peers[0];
    const candidate = { candidate: "candidate-test", sdpMid: "0", usernameFragment: "session" };
    peer.onicecandidate({ candidate: { toJSON: () => candidate } });
    const first = teacher.sent.find(item => item.type === "offer");
    await student.deliver(fromTeacher("offer", first.payload));
    await delay(175);
    const retry = teacher.sent.filter(item => item.type === "offer").at(-1);
    check(retry !== first && retry.payload.sdp === first.payload.sdp
        && teacher.sent.filter(item => item.type === "ice-candidate").length >= 2,
        "classroom: a missing answer resends the original offer and ICE");
    const remoteDescription = student.peers[0].remoteDescription;
    await student.deliver(fromTeacher("offer", retry.payload));
    const answers = student.sent.filter(item => item.type === "answer");
    check(answers.length === 2 && student.peers[0].remoteDescription === remoteDescription,
        "classroom: repeated offer replays the answer without reapplying SDP");
    await teacher.deliver(groupStudent(2, "answer", answers.at(-1).payload));
    peer.changeConnectionState("connected");
    const offers = teacher.sent.filter(item => item.type === "offer").length;
    await delay(80);
    check(teacher.sent.filter(item => item.type === "offer").length === offers && peer.iceRestarts === 0,
        "classroom: successful negotiation cancels outstanding retries");
    await teacher.api.cleanup();
    await student.api.cleanup();
}

async function studentRaisesHand() {
    const page = await loadClassroom("student", ["audio", "video"]);
    if (typeof page.api.setHandRaised !== "function") {
        check(false, "classroom: a student raising and lowering the hand sends it to the class and marks the own tile", "setHandRaised is missing");
        return;
    }
    await page.api.setHandRaised(true);
    const up = page.sent.filter((m) => m.type === "hand-state").pop()?.payload;
    const ownTile = page.document.tile("2");
    const marked = !!ownTile?.classList.contains("hand-raised");
    await page.api.setHandRaised(false);
    const down = page.sent.filter((m) => m.type === "hand-state").pop()?.payload;
    check(up?.h === 1 && down?.h === 0 && marked && !page.document.tile("2").classList.contains("hand-raised"),
        "classroom: a student raising and lowering the hand sends it to the class and marks the own tile",
        `up=${JSON.stringify(up)}, down=${JSON.stringify(down)}, marked=${marked}`);
}

async function teacherSeesRaisedHand() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(100);
    page.deliver(fromStudent("hand-state", { h: 1 }));
    await delay(20);
    const raised = page.events.filter((e) => e.event === "hand-state");
    const tile = page.document.tile("2");
    const marked = !!tile?.classList.contains("hand-raised");
    const first = page.document.roots.filmstrip.children[0]?.dataset.peerId ?? page.document.roots.mainStage.children[0]?.dataset.peerId;
    page.deliver(fromStudent("hand-state", { h: 0 }));
    await delay(20);
    const all = page.events.filter((e) => e.event === "hand-state");
    check(raised.length === 1 && raised[0].raised === true && String(raised[0].userId) === "2" && marked
        && all.length === 2 && all[1].raised === false && !page.document.tile("2").classList.contains("hand-raised"),
        "classroom: the teacher is told when a student raises and lowers the hand, and the student's tile is marked",
        `events=${all.map((e) => e.raised).join(",")}, marked=${marked}, firstTile=${first}`);
}

const layoutOf = (page) => ({
    stage: page.document.roots.mainStage.children.map((tile) => tile.dataset.peerId),
    strip: page.document.roots.filmstrip.children.map((tile) => tile.dataset.peerId)
});
// A page without pin buttons gets a stand-in that does nothing, so the checks fail instead of crashing.
const pinButtonOf = (page, key) => page.document.tile(key)?.querySelector(".pin-button") ?? { click() { }, textContent: "none" };

async function studentSeesTeacherPinnedAndCanUnpin() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: camera }));
    await delay(100);
    const pinnedAtStart = layoutOf(page);
    const label = pinButtonOf(page, "1")?.textContent;
    const markedPinned = page.document.tile("1").classList.contains("pinned");
    pinButtonOf(page, "1").click();
    const unpinned = layoutOf(page);
    const gridLayout = !page.document.roots.mediaCanvas.classList.contains("pinned-layout");
    pinButtonOf(page, "2").click();
    const selfPinned = layoutOf(page);
    check(pinnedAtStart.stage.join() === "1" && pinnedAtStart.strip.join() === "2" && markedPinned && label.includes("Bỏ ghim"),
        "classroom: a student joins with the teacher pinned on the stage and the others beside it",
        `stage=${pinnedAtStart.stage}, strip=${pinnedAtStart.strip}, button=${label}`);
    check(unpinned.stage.length === 2 && unpinned.strip.length === 0 && gridLayout,
        "classroom: unpinning the teacher returns to the grid",
        `stage=${unpinned.stage}, strip=${unpinned.strip}`);
    check(selfPinned.stage.join() === "2" && selfPinned.strip.join() === "1",
        "classroom: any tile can be pinned instead",
        `stage=${selfPinned.stage}, strip=${selfPinned.strip}`);
}

async function screenShareTakesStageThenTeacherIsPinnedAgain() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: camera }));
    await delay(100);
    pinButtonOf(page, "2").click();
    page.deliver(fromTeacher("screen-share-state", { sharing: true, ownerId: "1", streamId: "teacher-screen-1" }));
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o2", tracks: [...camera, screen] }));
    await delay(100);
    const sharing = layoutOf(page);
    page.deliver(fromTeacher("screen-share-state", { sharing: false }));
    await delay(50);
    const after = layoutOf(page);
    check(sharing.stage.join() === "teacher-screen" && sharing.strip.includes("1") && sharing.strip.includes("2")
        && after.stage.join() === "1" && playing(page.document.tile("1")),
        "classroom: a new screen share takes the stage, and afterwards the teacher is pinned again",
        `sharing stage=${sharing.stage}, after stage=${after.stage}`);
}

async function teacherStartsWithGridAndCanPinStudent() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(100);
    const start = layoutOf(page);
    pinButtonOf(page, "2").click();
    const pinned = layoutOf(page);
    check(start.stage.length === 2 && start.strip.length === 0 && pinned.stage.join() === "2" && pinned.strip.join() === "1",
        "classroom: the teacher starts with the grid (nothing pinned) and can pin a student",
        `start stage=${start.stage}, pinned stage=${pinned.stage}`);
}

async function tilesShowRoleLabels() {
    const page = await loadClassroom("student", ["audio", "video"]);
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o1", tracks: camera }));
    page.deliver(fromTeacher("screen-share-state", { sharing: true, ownerId: "1", streamId: "teacher-screen-1" }));
    page.deliver(fromTeacher("offer", { type: "offer", sdp: "o2", tracks: [...camera, screen] }));
    await delay(150);
    const label = (key) => page.document.tile(key)?.querySelector(".role-badge")?.textContent ?? "none";
    check(label("1") === "Teacher" && label("2") === "Student" && label("teacher-screen") === "Teacher",
        "classroom: every tile is labelled Teacher or Student, including the shared screen",
        `teacher=${label("1")}, self=${label("2")}, screen=${label("teacher-screen")}`);
}

async function newerConnectionEpochResetsPeerAndIgnoresStaleLeave() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    page.deliver({ ...fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }), connection_epoch: 1 });
    await delay(120);
    const firstPeer = page.peers[0];
    const firstOffers = page.sent.filter((s) => s.type === "offer").length;

    page.deliver({ ...fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }), connection_epoch: 2 });
    await delay(120);
    const secondOffers = page.sent.filter((s) => s.type === "offer").length;

    page.deliver({ ...fromStudent("participant-leave", { n: "S", reason: "disconnected" }), connection_epoch: 1 });
    await delay(60);

    const tileStillPresent = !!page.document.tile("2");
    check(firstOffers >= 1 && secondOffers > firstOffers && page.peers.length === 2 && firstPeer !== page.peers[1] && tileStillPresent,
        "classroom: newer connection_epoch resets the old peer and ignores stale epoch-1 leave",
        `firstOffers=${firstOffers}, secondOffers=${secondOffers}, peers=${page.peers.length}, tileStillPresent=${tileStillPresent}`);
}

async function iceRestartRetriesMoreThanOnceOnRepeatedFailure() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(120);
    const peer = page.peers[0];
    let restartCalls = 0;
    peer.restartIce = () => { restartCalls++; };
    page.deliver(fromStudent("answer", { type: "answer", sdp: "answer-1" }));
    await delay(80);

    peer.connectionState = "failed";
    peer.onconnectionstatechange?.();
    await delay(100);
    page.deliver(fromStudent("answer", { type: "answer", sdp: "answer-2" }));
    await delay(80);
    peer.connectionState = "failed";
    peer.onconnectionstatechange?.();
    await delay(100);

    check(restartCalls >= 2,
        "classroom: watchPeerConnection retries ICE restart more than once when connection keeps failing",
        `restartCalls=${restartCalls}`);
}

async function relaySignalingDropsStaleHandshakeSignalsWhileOffline() {
    const relayPath = path.join(__dirname, "../../CourseGuard/CourseGuard/Frontend/WebRTC/relay-signaling.js");
    const relaySource = fs.readFileSync(relayPath, "utf8");
    const createdSockets = [];
    class FakeWebSocket {
        constructor(url) {
            this.url = url;
            this.readyState = FakeWebSocket.CONNECTING;
            this.sent = [];
            createdSockets.push(this);
        }
        send(data) { this.sent.push(data); }
        close() { this.readyState = FakeWebSocket.CLOSED; }
    }
    FakeWebSocket.CONNECTING = 0;
    FakeWebSocket.OPEN = 1;
    FakeWebSocket.CLOSED = 3;

    const sandbox = {
        window: { setTimeout, clearTimeout, setInterval, clearInterval },
        WebSocket: FakeWebSocket,
        Blob: class { },
        ArrayBuffer,
        TextDecoder,
        Date,
        Math,
        console
    };
    sandbox.window.window = sandbox.window;
    vm.runInNewContext(relaySource, sandbox);

    const client = new sandbox.window.CourseGuardRelaySignaling({
        apiMode: false,
        relayWsUrl: "ws://localhost:8080/relay",
        roomId: "r1",
        sessionId: 1,
        userId: 10,
        role: "student",
        displayName: "S"
    });
    const startPromise = client.start();
    await Promise.resolve();
    const sock1 = createdSockets[0];
    sock1.readyState = FakeWebSocket.OPEN;
    sock1.onopen();
    await startPromise;

    sock1.readyState = FakeWebSocket.CLOSED;
    client.reconnectAttempts = 1;
    await client.send("offer", { type: "offer", sdp: "stale" }, "2");
    await client.send("answer", { type: "answer", sdp: "stale" }, "2");
    await client.send("ice-candidate", { candidate: "c1" }, "2");
    await client.send("participant-join", { n: "S" });
    await client.send("participant-leave", { n: "S" });
    await client.send("ping", { ts: 1 });
    await client.send("media-relay-start", {}, "2");
    await client.send("media-relay-stop", {}, "2");
    await client.send("media-relay-video", { f: "data:image/jpeg;base64,abc" }, "2");
    await client.send("media-state", { m: 0, c: 0 });

    const queuedTypes = client.pendingMessages.map((m) => JSON.parse(m).signal_type);
    await client.stop();
    check(!queuedTypes.includes("offer") && !queuedTypes.includes("answer") && !queuedTypes.includes("ice-candidate")
        && !queuedTypes.includes("participant-join") && !queuedTypes.includes("participant-leave") && !queuedTypes.includes("ping")
        && !queuedTypes.includes("media-relay-start") && !queuedTypes.includes("media-relay-stop") && !queuedTypes.includes("media-relay-video")
        && queuedTypes.includes("media-state"),
        "relay-signaling: drops stale handshake/ICE/relay messages while offline but keeps state updates",
        `queuedTypes=${JSON.stringify(queuedTypes)}`);
}

async function mediaRelayFallbackActivatesOnIceFailureAndStopsOnRecovery() {
    const page = await loadClassroom("teacher", ["audio", "video"]);
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(120);
    const peer = page.peers[0];
    page.deliver(fromStudent("answer", { type: "answer", sdp: "answer-1" }));
    await delay(60);

    // Exhaust ICE restart attempts by failing repeatedly.
    for (let i = 0; i < 4; i++) {
        peer.connectionState = "failed";
        peer.onconnectionstatechange?.();
        await delay(90);
        if (peer.signalingState === "have-local-offer") {
            page.deliver(fromStudent("answer", { type: "answer", sdp: `answer-${i + 2}` }));
            await delay(40);
        }
    }

    const relayStarted = page.sent.some((s) => s.type === "media-relay-start" && s.receiverId === "2");
    // Malformed non-data:image URL must be ignored; valid frame renders relay-video.
    page.deliver(fromStudent("media-relay-video", { f: "javascript:alert(1)" }));
    page.deliver(fromStudent("media-relay-video", { f: "data:image/jpeg;base64,testframe" }));
    // Student spoofed screen-share-state must be ignored.
    page.deliver(fromStudent("screen-share-state", { sharing: true, ownerId: "2" }));
    await delay(40);
    const tile = page.document.tile("2");
    const relayImg = tile?.querySelector(".relay-video");
    const hasRelayFrame = relayImg?.src === "data:image/jpeg;base64,testframe" && tile?.classList.contains("relay-active");
    const spoofBlocked = !page.document.tile("teacher-screen");

    // Recover WebRTC connection -> relay mode stops cleanly.
    peer.connectionState = "connected";
    peer.onconnectionstatechange?.();
    await delay(40);
    const relayStopped = page.sent.some((s) => s.type === "media-relay-stop" && s.receiverId === "2");
    const relayCleared = !tile?.classList.contains("relay-active");

    check(relayStarted && hasRelayFrame && spoofBlocked && relayStopped && relayCleared,
        "classroom: activates WebSocket media relay fallback on ICE failure and disables it when WebRTC connects",
        `relayStarted=${relayStarted}, hasRelayFrame=${hasRelayFrame}, spoofBlocked=${spoofBlocked}, relayStopped=${relayStopped}, relayCleared=${relayCleared}`);
}

async function mediaRelayFallbackActivatesOnStalledConnectingPeer() {
    const page = await loadClassroom("teacher", ["audio", "video"], { _fastRelayFallback: true });
    page.deliver(fromStudent("participant-join", { n: "S", r: "student", c: 1, m: 1 }));
    await delay(20);
    const peer = page.peers[0];
    peer.connectionState = "connecting";
    peer.onconnectionstatechange?.();
    await delay(100);

    const relayStarted = page.sent.some((s) => s.type === "media-relay-start" && s.receiverId === "2");
    peer.connectionState = "connected";
    peer.onconnectionstatechange?.();
    await delay(30);
    const relayStopped = page.sent.some((s) => s.type === "media-relay-stop" && s.receiverId === "2");
    await page.api.cleanup();

    check(relayStarted && relayStopped,
        "classroom: activates media relay fallback when peer stalls in connecting state",
        `relayStarted=${relayStarted}, relayStopped=${relayStopped}`);
}

async function dockHasChatIconWithoutRoomOrRelayText() {
    const html = fs.readFileSync(path.join(__dirname, "../../CourseGuard/CourseGuard/Frontend/WebRTC/classroom.html"), "utf8");
    const css = fs.readFileSync(path.join(__dirname, "../../CourseGuard/CourseGuard/Frontend/WebRTC/classroom.css"), "utf8");
    const openBraces = (css.match(/\{/g) || []).length;
    const closeBraces = (css.match(/\}/g) || []).length;
    const cssValid = openBraces === closeBraces && !/\.meet-dock\s*\{\s*\.meet-dock\s*\{/.test(css);
    const hasNoExtras = !html.includes("meetRoomCode")
        && !html.includes("btnCopyRoom")
        && !html.includes("meetNetBadge")
        && !html.includes("meetParticipantCount")
        && html.includes("btnDockChat");

    const page = await loadClassroom("student", ["audio", "video"]);
    page.document.roots.btnDockChat.click();
    const postedChatAction = page.events.some((m) => m.type === "classroom-event" && m.event === "meet-action" && m.action === "toggle-chat");
    const hasSvg = page.document.roots.btnDockChat.children.some((c) => String(c.tagName || "").toUpperCase() === "SVG");
    await page.api.cleanup();

    check(cssValid && hasNoExtras && postedChatAction && hasSvg,
        "classroom: compact dock renders chat icon without room/relay labels and posts toggle-chat",
        `cssValid=${cssValid}, hasNoExtras=${hasNoExtras}, postedChatAction=${postedChatAction}, hasSvg=${hasSvg}`);
}

(async () => {
    await overlappingOffersAndCandidates();
    await teacherWithoutMicrophoneStillReceivesAudio();
    await teacherWithoutDevicesStillReceivesBoth();
    await studentAddsNoExtraTransceivers();
    await remoteAudioSurvivesLayoutAndRecoversAfterBlockedPlayback();
    await microphoneCanBeRecoveredWhileConnected();
    await screenShareRoundTripKeepsTeacherLive();
    await screenOfTeacherWithoutDevicesIsShownAsScreen();
    await joinWithMicAndCameraOff();
    await joinWithDefaultsTurnsDevicesOn();
    await cameraToggleReleasesAndReacquiresDevice();
    await twoStudentsChooseSingleOfferer();
    await fourPeopleOpenGalleryAndPreserveCameraState();
    await fourthPeerFailureDoesNotResetClassroom();
    await classroomRetriesLostHandshake();
    await studentRaisesHand();
    await teacherSeesRaisedHand();
    await studentSeesTeacherPinnedAndCanUnpin();
    await screenShareTakesStageThenTeacherIsPinnedAgain();
    await teacherStartsWithGridAndCanPinStudent();
    await tilesShowRoleLabels();
    await newerConnectionEpochResetsPeerAndIgnoresStaleLeave();
    await iceRestartRetriesMoreThanOnceOnRepeatedFailure();
    await relaySignalingDropsStaleHandshakeSignalsWhileOffline();
    await mediaRelayFallbackActivatesOnIceFailureAndStopsOnRecovery();
    await mediaRelayFallbackActivatesOnStalledConnectingPeer();
    await dockHasChatIconWithoutRoomOrRelayText();
    console.log(failed ? `RESULT: ${failed} failed.` : "RESULT: all classroom page tests passed.");
    process.exit(failed ? 1 : 0);
})();
