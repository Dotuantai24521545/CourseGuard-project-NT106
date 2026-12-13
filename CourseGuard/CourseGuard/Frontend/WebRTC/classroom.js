(() => {
    window.onerror = function (message, source, lineno, colno, error) {
        window.chrome?.webview?.postMessage({
            type: "classroom-event",
            event: "error",
            ts: Date.now(),
            reason: `JS Error: ${message} at ${source}:${lineno}:${colno}`
        });
    };
    window.onunhandledrejection = function (event) {
        window.chrome?.webview?.postMessage({
            type: "classroom-event",
            event: "error",
            ts: Date.now(),
            reason: `JS Promise Rejection: ${event.reason?.message || event.reason}`
        });
    };

    const MAX_STUDENTS = 5;
    const CAMERA_MAX_BITRATE = 450_000;
    const OFFER_RETRY_MS = 2500;
    const ICE_CONNECT_TIMEOUT_MS = 12000;
    const RELAY_FALLBACK_DELAY_MS = 6000;
    const MAX_OFFER_RETRIES = 3;
    const MAX_ICE_RESTARTS = 3;
    const MAX_REPLAY_CANDIDATES = 32;
    const RELAY_VIDEO_INTERVAL_MS = 200;
    const RELAY_AUDIO_TIMESLICE_MS = 400;
    const TEACHER_ROLE = "teacher";
    const STUDENT_ROLE = "student";
    const SCREEN_KEY = "teacher-screen";
    const canvas = document.getElementById("mediaCanvas");
    const mainStage = document.getElementById("mainStage");
    const filmstrip = document.getElementById("filmstrip");
    const resumeAudioButton = document.getElementById("resumeAudio");
    const meetRoomCodeEl = document.getElementById("meetRoomCode");
    const btnCopyRoom = document.getElementById("btnCopyRoom");
    const meetNetBadgeEl = document.getElementById("meetNetBadge");
    const meetParticipantCountEl = document.getElementById("meetParticipantCount");
    const btnDockMic = document.getElementById("btnDockMic");
    const btnDockCam = document.getElementById("btnDockCam");
    const btnDockHand = document.getElementById("btnDockHand");
    const btnDockScreen = document.getElementById("btnDockScreen");
    const btnDockLeave = document.getElementById("btnDockLeave");

    const state = {
        config: null,
        signaling: null,
        started: false,
        joinedAt: new Date().toISOString(),
        localStream: null,
        localCameraTrack: null,
        localAudioTrack: null,
        micRequest: 0,
        screenTrack: null,
        screenStream: null,
        micEnabled: true,
        cameraEnabled: true,
        handRaised: false,
        screenSharing: false,
        peers: new Map(),
        remoteAudio: new Map(),
        participants: new Map(),
        remoteConnections: new Map(),
        relayPeers: new Set(),
        relayVideoTimer: null,
        relayVideoSource: null,
        relayCanvas: null,
        relayAudioCtx: null,
        relayAudioSource: null,
        relayAudioProcessor: null,
        relayAudioTrackId: null,
        relayPlaybackCtx: null,
        relayPlayCursor: new Map(),
        lastPeerRoute: "",
        lastPeerRttMs: null,
        makingOffers: new Set(),
        pendingIceCandidates: new Map(),
        signalChains: new Map(),
        announcedPeerIds: new Set(),
        presenceTimers: [],
        currentScreenShareOwnerId: null,
        pendingScreenShareOwnerId: null,
        screenShareStreamId: null,
        // Pinning (like Meet/Teams): the pinned tile fills the stage, the rest go to the side.
        // Until the user picks, a student sees the teacher pinned and a new screen share takes
        // the stage; pinChosen records that the user pinned or unpinned something themselves.
        pinChosen: false,
        pinnedKey: null,
        effectivePinnedKey: null,
        screenShareShown: false,
        tileCache: new Map()
    };

    function post(event, payload = {}) {
        window.chrome?.webview?.postMessage({
            type: "classroom-event",
            event,
            ts: Date.now(),
            ...payload
        });
    }

    function postState(stateName, reason = null) {
        window.chrome?.webview?.postMessage({
            type: "webrtc-state",
            state: stateName,
            reason
        });
    }

    function reportError(error, fallbackMessage) {
        const message = error?.message || fallbackMessage || "Lỗi WebRTC không xác định.";
        post("error", { reason: message });
        postState("failed", message);
    }

    function parseStunUrls(value) {
        if (Array.isArray(value)) {
            return value.filter(Boolean);
        }

        return String(value || "stun:stun.l.google.com:19302")
            .split(",")
            .map((item) => item.trim())
            .filter(Boolean);
    }

    function parseIceServers(config) {
        if (Array.isArray(config.iceServers) && config.iceServers.length > 0) {
            return config.iceServers
                .filter((server) => server && server.urls)
                .map((server) => ({
                    urls: Array.isArray(server.urls) ? server.urls : String(server.urls).split(",").map((item) => item.trim()).filter(Boolean),
                    username: server.username || undefined,
                    credential: server.credential || undefined
                }));
        }

        return parseStunUrls(config.stunUrls).map((url) => ({ urls: url }));
    }

    function getConfig() {
        const config = window.__COURSEGUARD_WEBRTC_CONFIG__;
        if (!config) {
            throw new Error("WebRTC config chưa được C# inject vào WebView2.");
        }

        const required = ["sessionId", "roomId", "userId", "role"];
        for (const key of required) {
            if (config[key] === undefined || config[key] === null || config[key] === "") {
                throw new Error(`Thiếu cấu hình WebRTC: ${key}`);
            }
        }

        if (!config.relayWsUrl && (!config.supabaseUrl || !config.supabaseAnonKey)) {
            throw new Error("Thiếu cấu hình WebRTC signaling: cần RELAY_WS_URL hoặc SUPABASE_URL/SUPABASE_ANON_KEY.");
        }

        return {
            ...config,
            userId: String(config.userId),
            role: String(config.role).toLowerCase(),
            displayName: config.displayName || config.role,
            stunUrls: parseStunUrls(config.stunUrls),
            forceRelay: config.forceRelay === true,
            iceFallbackWarning: config.iceFallbackWarning || null,
            iceServers: parseIceServers(config)
        };
    }

    function createSvgIcon(pathData, size = 18) {
        if (typeof document.createElementNS !== "function") return null;
        const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        if (!svg || typeof svg.tagName !== "string") return null;
        svg.setAttribute("width", String(size));
        svg.setAttribute("height", String(size));
        svg.setAttribute("viewBox", "0 0 24 24");
        svg.setAttribute("fill", "currentColor");
        svg.setAttribute("aria-hidden", "true");
        const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
        path.setAttribute("d", pathData);
        svg.appendChild(path);
        return svg;
    }

    const SVG_PATHS = {
        micOn: "M12 14a3 3 0 0 0 3-3V5a3 3 0 0 0-6 0v6a3 3 0 0 0 3 3zm5-3a5 5 0 0 1-10 0H5a7 7 0 0 0 6 6.92V21h2v-3.08A7 7 0 0 0 19 11h-2z",
        micOff: "M19 11h-1.7c0 .74-.16 1.43-.43 2.05l1.23 1.23A6.92 6.92 0 0 0 19 11zm-4.02.17c0-.06.02-.11.02-.17V5a3 3 0 0 0-5.94-.64l5.92 5.92zM4.27 3L3 4.27l6.01 6.01V11a3 3 0 0 0 3 3c.22 0 .44-.03.65-.08l1.66 1.66A4.92 4.92 0 0 1 12 16a5 5 0 0 1-5-5H5a7 7 0 0 0 6 6.92V21h2v-3.08a6.94 6.94 0 0 0 2.54-.9l4.19 4.19L21 19.93 4.27 3z",
        camOn: "M17 10.5V7a1 1 0 0 0-1-1H4a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-3.5l4 4v-11l-4 4z",
        camOff: "M21 6.5l-4 4V7a1 1 0 0 0-1-1H9.82L21 17.18V6.5zM3.27 2L2 3.27 4.73 6H4a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h12c.21 0 .39-.08.54-.18L19.73 21 21 19.73 3.27 2z",
        hand: "M21 7c0-.83-.67-1.5-1.5-1.5S18 6.17 18 7v4h-1V3.5C17 2.67 16.33 2 15.5 2S14 2.67 14 3.5V11h-1V2.5C13 1.67 12.33 1 11.5 1S10 1.67 10 2.5V11H9V4.5C9 3.67 8.33 3 7.5 3S6 3.67 6 4.5v10.09l-2.4-2.4a1.5 1.5 0 0 0-2.12 2.12l4.94 4.94A4 4 0 0 0 9.24 20.5H17a4 4 0 0 0 4-4V7z",
        screen: "M21 3H3c-1.11 0-2 .89-2 2v12a2 2 0 0 0 2 2h5v2h8v-2h5c1.1 0 2-.9 2-2V5a2 2 0 0 0-2-2zm0 14H3V5h18v12zm-9-9l-4 4h3v4h2v-4h3l-4-4z",
        leave: "M12 9c-1.6 0-3.15.25-4.6.72v3.1c0 .39-.23.74-.56.9-.98.49-1.87 1.12-2.66 1.85-.18.18-.43.28-.7.28-.28 0-.53-.11-.71-.29L.29 13.08a.956.956 0 0 1 0-1.36C3.35 8.68 7.45 7 12 7s8.65 1.68 11.71 4.72c.18.18.29.43.29.71 0 .28-.11.53-.29.71l-2.48 2.48c-.18.18-.43.29-.71.29-.27 0-.52-.11-.7-.28-.79-.74-1.69-1.36-2.67-1.85-.33-.16-.56-.5-.56-.9v-3.1C15.15 9.25 13.6 9 12 9z"
    };

    function setButtonSvg(button, pathData) {
        if (!button) return;
        button.textContent = "";
        const svg = createSvgIcon(pathData, 20);
        if (svg) button.appendChild(svg);
    }

    function updateMeetDock() {
        if (meetRoomCodeEl && state.config?.sessionId) {
            meetRoomCodeEl.textContent = `Phòng #${state.config.sessionId}`;
        }
        if (meetParticipantCountEl) {
            meetParticipantCountEl.textContent = `${state.participants.size + 1} người`;
        }
        if (btnDockMic) {
            setButtonSvg(btnDockMic, state.micEnabled ? SVG_PATHS.micOn : SVG_PATHS.micOff);
            btnDockMic.classList.toggle("off", !state.micEnabled);
        }
        if (btnDockCam) {
            setButtonSvg(btnDockCam, state.cameraEnabled ? SVG_PATHS.camOn : SVG_PATHS.camOff);
            btnDockCam.classList.toggle("off", !state.cameraEnabled);
        }
        if (btnDockHand) {
            setButtonSvg(btnDockHand, SVG_PATHS.hand);
            btnDockHand.classList.toggle("hidden", isTeacher());
            btnDockHand.classList.toggle("active", state.handRaised);
        }
        if (btnDockScreen) {
            setButtonSvg(btnDockScreen, SVG_PATHS.screen);
            btnDockScreen.classList.toggle("hidden", !isTeacher());
            btnDockScreen.classList.toggle("active", state.screenSharing);
        }
        if (btnDockLeave) {
            setButtonSvg(btnDockLeave, SVG_PATHS.leave);
        }
        if (meetNetBadgeEl) {
            const hasRelay = state.relayPeers.size > 0;
            meetNetBadgeEl.classList.toggle("relay", hasRelay);
            const rttText = typeof state.lastPeerRttMs === "number" && state.lastPeerRttMs >= 0
                ? ` (${state.lastPeerRttMs}ms)`
                : typeof state.signaling?.lastRttMs === "number" ? ` (${state.signaling.lastRttMs}ms)` : "";
            if (hasRelay) {
                meetNetBadgeEl.textContent = `Relay Fallback${rttText}`;
            } else if (state.lastPeerRoute) {
                meetNetBadgeEl.textContent = `${state.lastPeerRoute}${rttText}`;
            } else if (state.started) {
                meetNetBadgeEl.textContent = `Đã kết nối${rttText}`;
            }
        }
    }

    function isTeacher() {
        return state.config?.role === TEACHER_ROLE;
    }

    function isStudent() {
        return state.config?.role === STUDENT_ROLE;
    }

    function makePeerKey(peerId) {
        return String(peerId);
    }

    function initials(name) {
        const value = String(name || "CG").trim();
        if (!value) return "CG";
        const parts = value.split(/\s+/).slice(0, 2);
        return parts.map((part) => part[0]?.toUpperCase() || "").join("") || "CG";
    }

    function syncRemoteScreenStream(ownerId = state.currentScreenShareOwnerId) {
        if (!ownerId) {
            state.screenStream = null;
            return false;
        }

        const owner = state.participants.get(makePeerKey(ownerId));
        state.screenStream = owner?.screenStream || null;
        return !!state.screenStream;
    }

    function isRemoteScreenOwner(peerId) {
        return !!state.currentScreenShareOwnerId && makePeerKey(peerId) === makePeerKey(state.currentScreenShareOwnerId);
    }

    function createTile(id, displayName, stream, options = {}) {
        const key = makePeerKey(id);
        let tile = state.tileCache.get(key);
        let video;
        let placeholder;

        if (!tile) {
            tile = document.createElement("article");
            tile.className = "video-tile";
            tile.dataset.peerId = key;

            video = document.createElement("video");
            video.autoplay = true;
            video.playsInline = true;
            video.disablePictureInPicture = true;
            video.addEventListener("loadeddata", () => tile.classList.remove("video-waiting"));
            video.addEventListener("emptied", () => {
                tile.classList.toggle("video-waiting", !tile.classList.contains("screen"));
            });

            const relayImg = document.createElement("img");
            relayImg.className = "relay-video";
            relayImg.alt = "";

            placeholder = document.createElement("div");
            placeholder.className = "video-placeholder";

            const avatarCircle = document.createElement("div");
            avatarCircle.className = "avatar-circle";

            const avatarName = document.createElement("div");
            avatarName.className = "avatar-name";

            placeholder.append(avatarCircle, avatarName);

            const handBadge = document.createElement("div");
            handBadge.className = "hand-badge";
            handBadge.textContent = "Giơ tay";

            const pinButton = document.createElement("button");
            pinButton.type = "button";
            pinButton.className = "pin-button";
            pinButton.addEventListener("click", (event) => {
                event?.stopPropagation?.();
                togglePin(tile.dataset.peerId);
            });

            const tileFooter = document.createElement("div");
            tileFooter.className = "tile-footer";
            const micIcon = document.createElement("span");
            micIcon.className = "tile-mic-icon";
            const tileName = document.createElement("span");
            tileName.className = "tile-name";
            tileFooter.append(micIcon, tileName);

            // Bottom-right label with the account's role, so the teacher (and whose screen is
            // shown) is easy to tell apart from the students.
            const roleBadge = document.createElement("div");
            roleBadge.className = "role-badge";
            tile.append(video, relayImg, placeholder, handBadge, tileFooter, pinButton, roleBadge);
            state.tileCache.set(key, tile);
        } else {
            video = tile.querySelector("video");
            placeholder = tile.querySelector(".video-placeholder");
        }

        tile.dataset.peerId = key;
        tile.classList.toggle("screen", !!options.screen);
        tile.classList.toggle("muted", !!options.muted);
        tile.classList.toggle("focused", !!options.focused);
        tile.classList.toggle("camera-off", !!options.cameraOff);
        tile.classList.toggle("strip-tile", !!options.strip);
        tile.classList.toggle("hand-raised", !!options.handRaised);
        tile.classList.toggle("pinned", !!options.pinned);
        const roleBadge = tile.querySelector(".role-badge");
        if (roleBadge) {
            const role = String(options.role || "").toLowerCase();
            roleBadge.textContent = role === TEACHER_ROLE ? "Teacher" : role === STUDENT_ROLE ? "Student" : "";
            roleBadge.classList.toggle("teacher", role === TEACHER_ROLE);
            roleBadge.classList.toggle("hidden", !roleBadge.textContent);
        }
        const pinButton = tile.querySelector(".pin-button");
        if (pinButton) {
            pinButton.textContent = options.pinned ? "Bỏ ghim" : "Ghim";
            pinButton.title = options.pinned ? "Bỏ ghim, trở về lưới" : "Ghim để phóng to";
        }
        const tileName = tile.querySelector(".tile-name");
        if (tileName) {
            tileName.textContent = displayName || "CourseGuard";
        }
        const micIcon = tile.querySelector(".tile-mic-icon");
        if (micIcon) {
            micIcon.textContent = "";
            const svg = createSvgIcon(options.muted ? SVG_PATHS.micOff : SVG_PATHS.micOn, 14);
            if (svg) micIcon.appendChild(svg);
        }
        tile.classList.toggle("relay-active", state.relayPeers.has(key) && !!tile.querySelector(".relay-video")?.src);
        video.muted = true;

        if (video.srcObject !== (stream || null)) {
            video.srcObject = stream || null;
        }
        tile.classList.toggle("video-waiting", !options.screen && (!stream || video.readyState < 2));
        const interrupted = options.connectionState === "disconnected" || options.connectionState === "failed";
        tile.classList.toggle("video-interrupted", interrupted);
        placeholder.dataset.status = interrupted
            ? "Kết nối video gián đoạn"
            : options.cameraOff ? "Camera đang tắt" : "Đang chờ hình ảnh";

        const avatarCircle = placeholder.querySelector(".avatar-circle");
        const avatarName = placeholder.querySelector(".avatar-name");
        if (avatarCircle) avatarCircle.textContent = initials(displayName);
        if (avatarName) avatarName.textContent = displayName || "CourseGuard";
        return tile;
    }

    function removeTile(peerId) {
        const key = makePeerKey(peerId);
        const tile = state.tileCache.get(key);
        if (tile) {
            const video = tile.querySelector("video");
            if (video) video.srcObject = null;
            tile.remove();
            state.tileCache.delete(key);
        }
    }

    function moveTile(parent, tile) {
        if (tile.parentElement !== parent) {
            parent.appendChild(tile);
        }
        resumeTileVideo(tile);
    }

    // The browser pauses a video element when detachUnusedTiles takes its tile out of the page, and
    // putting the tile back does not restart it (autoplay only applies when a new source loads).
    // Tiles are cached and come back with the same stream, so resume the video after a layout change.
    function resumeTileVideo(tile) {
        const video = tile.querySelector("video");
        if (video?.srcObject && video.paused) {
            video.play()?.catch?.(() => { });
        }
    }

    async function playRemoteAudio(key, output) {
        try {
            await output.element.play();
            output.blocked = false;
        } catch (error) {
            if (state.remoteAudio.get(key) !== output) return;
            if (!output.blocked) post("log", { message: `Không phát được âm thanh của ${key}: ${error.message}` });
            output.blocked = true;
        }
        resumeAudioButton.hidden = ![...state.remoteAudio.values()].some(item => item.blocked);
    }

    function attachRemoteAudio(key, track) {
        const existing = state.remoteAudio.get(key);
        if (existing?.track === track) return;
        removeRemoteAudio(key);

        // Keep audio connected independently of tiles, pinning and screen-share layout changes.
        const element = document.createElement("audio");
        element.autoplay = true;
        element.srcObject = new MediaStream([track]);
        const output = { track, element, blocked: false };
        state.remoteAudio.set(key, output);
        document.body.appendChild(element);
        void playRemoteAudio(key, output);
    }

    function removeRemoteAudio(key) {
        const output = state.remoteAudio.get(key);
        if (!output) return;
        state.remoteAudio.delete(key);
        output.element.srcObject = null;
        output.element.remove();
        resumeAudioButton.hidden = ![...state.remoteAudio.values()].some(item => item.blocked);
    }

    function detachUnusedTiles(activeKeys) {
        for (const [key, tile] of state.tileCache.entries()) {
            if (!activeKeys.has(key) && tile.parentElement) {
                tile.remove();
            }
        }
    }

    function teacherParticipantKey() {
        for (const participant of state.participants.values()) {
            if (participant.role === TEACHER_ROLE) return makePeerKey(participant.id);
        }
        return null;
    }

    // Which tile fills the stage, or null for the plain grid.
    function resolvePinnedKey(availableKeys, hasScreenShare) {
        if (state.pinChosen) {
            if (!state.pinnedKey) return null;
            if (availableKeys.has(state.pinnedKey)) return state.pinnedKey;
            // The pinned person left or the pinned screen ended: back to the default.
            state.pinChosen = false;
            state.pinnedKey = null;
        }
        if (hasScreenShare) return SCREEN_KEY;
        if (isStudent() && availableKeys.size < 4) {
            const teacherKey = teacherParticipantKey();
            if (teacherKey && availableKeys.has(teacherKey)) return teacherKey;
        }
        return null;
    }

    function togglePin(key) {
        const target = key === undefined || key === null ? null : makePeerKey(key);
        state.pinChosen = true;
        state.pinnedKey = target && target !== state.effectivePinnedKey ? target : null;
        renderLayout();
        post("pin-changed", { pinned: state.effectivePinnedKey });
    }

    function renderLayout() {
        if (!canvas || !mainStage || !filmstrip || !state.config) return;

        const hasScreenShare = state.screenSharing && !!state.screenStream;
        // A new presentation takes the stage even if the user had pinned someone, as in Meet.
        if (hasScreenShare && !state.screenShareShown) {
            state.pinChosen = false;
            state.pinnedKey = null;
        }
        state.screenShareShown = hasScreenShare;

        const localKey = makePeerKey(state.config.userId || "local");
        // Raised hands come first so the teacher sees them even when the side column is full.
        const participantsInOrder = [...state.participants.values()]
            .sort((a, b) => (b.handRaised === true) - (a.handRaised === true));
        const availableKeys = new Set([localKey, ...participantsInOrder.map((participant) => makePeerKey(participant.id))]);
        if (hasScreenShare) availableKeys.add(SCREEN_KEY);
        const pinned = resolvePinnedKey(availableKeys, hasScreenShare);
        state.effectivePinnedKey = pinned;
        mainStage.dataset.columns = availableKeys.size >= 5 ? "3" : availableKeys.size >= 2 ? "2" : "1";
        const placement = (key) => ({ pinned: pinned === key, focused: pinned === key, strip: !!pinned && pinned !== key });

        const tiles = [];
        const localName = state.config.displayName || "Bạn";
        tiles.push([localKey, createTile(localKey, localName, state.localStream, {
            muted: !state.micEnabled,
            role: state.config.role,
            handRaised: state.handRaised,
            cameraOff: !state.cameraEnabled,
            ...placement(localKey)
        })]);

        if (hasScreenShare) {
            const owner = state.participants.get(makePeerKey(state.currentScreenShareOwnerId || ""));
            const screenTitle = owner?.displayName ? `Màn hình ${owner.displayName}` : "Màn hình giáo viên";
            tiles.unshift([SCREEN_KEY, createTile(SCREEN_KEY, screenTitle, state.screenStream, {
                screen: true,
                role: owner?.role || (isTeacher() ? TEACHER_ROLE : ""),
                cameraOff: false,
                ...placement(SCREEN_KEY)
            })]);
        }

        // Keep the presenter's camera beside the shared screen; the side column scrolls.
        for (const participant of participantsInOrder) {
            const participantKey = makePeerKey(participant.id);
            tiles.push([participantKey, createTile(participantKey, participant.displayName, participant.cameraStream || participant.stream || null, {
                muted: participant.micEnabled === false,
                cameraOff: participant.cameraEnabled === false,
                connectionState: participant.connectionState,
                role: participant.role,
                handRaised: participant.handRaised === true,
                ...placement(participantKey)
            })]);
        }

        canvas.classList.toggle("pinned-layout", !!pinned);
        canvas.classList.toggle("screen-share", pinned === SCREEN_KEY);
        canvas.classList.toggle("screen-share-mode", pinned === SCREEN_KEY);
        canvas.classList.toggle("has-filmstrip", false);

        for (const [key, tile] of tiles) {
            moveTile(pinned && key !== pinned ? filmstrip : mainStage, tile);
        }
        detachUnusedTiles(new Set(tiles.map(([key]) => key)));
        updateMeetDock();
    }

    async function start() {
        if (state.started) return;

        try {
            state.config = getConfig();
            state.joinedAt = new Date().toISOString();
            postState("requesting-device");
            await startLocalMedia();
            postState("media-ready");

            if (state.config.relayWsUrl && window.CourseGuardRelaySignaling) {
                state.signaling = new window.CourseGuardRelaySignaling(state.config, (message) => {
                    post("log", { message });
                }, { joinedAt: state.joinedAt });
            } else {
                state.signaling = new window.CourseGuardSupabaseTableSignaling(state.config, (message) => {
                    post("log", { message });
                }, { joinedAt: state.joinedAt });
            }
            state.signaling.onSignal(handleSignal);
            // Relay signaling only: after a network blip the server may have told peers we left.
            state.signaling.onReconnected?.(() => {
                if (state.started) announcePresence();
            });
            state.signaling.onTerminated?.(async ({ code, reason }) => {
                if (code === 4001) {
                    post("room-closed", { reason });
                    await cleanup(false, true);
                    return;
                }
                reportError(new Error(reason), "Mất kết nối máy chủ lớp học.");
                await cleanup(false, false);
            });
            await state.signaling.start();

            state.started = true;
            const hasTurn = (state.config.iceServers || []).some((server) => {
                const urls = Array.isArray(server.urls) ? server.urls : [server.urls];
                return urls.some((u) => /^turns?:/i.test(String(u || "")));
            });
            if (state.config.iceFallbackWarning) {
                post("log", { message: state.config.iceFallbackWarning });
            } else if (!hasTurn) {
                post("log", { message: "Cảnh báo: Chưa cấu hình TURN server (chỉ dùng STUN). Hệ thống sẽ dùng WebSocket Media Relay khi ICE bị chặn." });
            }
            announcePresence();
            postState("started");
            post("started", { userId: state.config.userId, role: state.config.role });
            renderLayout();
            updateMeetDock();
        } catch (error) {
            reportError(error, "Không thể khởi tạo WebRTC.");
            await cleanup(false, false);
        }
    }

    async function startLocalMedia() {
        if (!navigator.mediaDevices?.getUserMedia) {
            throw new Error("WebView2 hiện tại không hỗ trợ getUserMedia. Hãy cập nhật Microsoft Edge WebView2 Runtime.");
        }

        const stream = new MediaStream();
        const audioTrack = await requestMicrophoneTrack();
        const wantCamera = state.config.cameraEnabled !== false;
        const videoTrack = wantCamera ? await requestCameraTrack() : null;


        if (audioTrack) stream.addTrack(audioTrack);
        if (videoTrack) stream.addTrack(videoTrack);
        if (stream.getTracks().length === 0) {
            post("media-warning", { kind: "system", reason: "Không tìm thấy thiết bị thu âm/hình khả dụng. Kết nối chế độ chỉ nghe/xem." });
        }

        // Start with what the user picked before joining (both on when nothing was picked). A
        // device that is missing stays off whatever was picked.
        const wantMic = state.config.micEnabled !== false;
        if (audioTrack) audioTrack.enabled = wantMic;
        if (videoTrack) videoTrack.enabled = wantCamera;

        state.localStream = stream;
        state.localAudioTrack = audioTrack;
        watchMicrophoneTrack(audioTrack);
        state.localCameraTrack = videoTrack;
        state.micEnabled = !!audioTrack && wantMic;
        state.cameraEnabled = !!videoTrack && wantCamera;
        // The native buttons show this state, so they never say "off" while a device is live.
        post("local-media-state", {
            mic: state.micEnabled,
            camera: state.cameraEnabled,
            hasMic: !!audioTrack,
            hasCamera: !!videoTrack
        });
        renderLayout();
    }

    function requestMicrophoneTrack() {
        return requestTrack("audio", {
            audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true },
            video: false
        });
    }

    function watchMicrophoneTrack(track) {
        track?.addEventListener?.("ended", () => {
            if (state.localAudioTrack === track) void setMicEnabled(false);
        }, { once: true });
    }

    function requestCameraTrack() {
        return requestTrack("video", {
            audio: false,
            video: {
                width: { ideal: 640 },
                height: { ideal: 360 },
                frameRate: { ideal: 15, max: 20 }
            }
        });
    }

    async function requestTrack(kind, constraints) {
        try {
            const stream = await navigator.mediaDevices.getUserMedia(constraints);
            const selected = kind === "video" ? stream.getVideoTracks()[0] : stream.getAudioTracks()[0];
            for (const track of stream.getTracks()) {
                if (track !== selected) track.stop();
            }
            return selected || null;
        } catch (error) {
            post("media-warning", { kind, reason: error?.message || String(error) });
            return null;
        }
    }

    function compactParticipantPayload() {
        return {
            n: state.config.displayName,
            r: state.config.role,
            c: state.cameraEnabled ? 1 : 0,
            m: state.micEnabled ? 1 : 0,
            h: state.handRaised ? 1 : 0,
            t: state.joinedAt
        };
    }

    function announcePresence() {
        const delays = [0, 700, 1800, 3500];
        for (const delay of delays) {
            const timer = window.setTimeout(() => {
                void state.signaling?.send("participant-join", compactParticipantPayload());
            }, delay);
            state.presenceTimers.push(timer);
        }
    }

    function normalizeParticipant(row) {
        const payload = row.payload || {};
        return {
            id: String(row.sender_id),
            role: String(row.sender_role || payload.r || "").toLowerCase(),
            displayName: payload.n || payload.displayName || row.sender_name || row.sender_id,
            cameraEnabled: payload.c === undefined ? payload.cameraEnabled : payload.c === 1 || payload.c === true,
            micEnabled: payload.m === undefined ? payload.micEnabled : payload.m === 1 || payload.m === true,
            // Only presence and hand messages carry h; other signals leave the hand as it was.
            handRaised: payload.h === undefined ? undefined : payload.h === 1,
            cameraStream: null,
            screenStream: null,
            stream: null
        };
    }

    function createPeerConnection(peerId) {
        const key = makePeerKey(peerId);
        const existing = state.peers.get(key);
        if (existing) return existing;

        const peer = new RTCPeerConnection({
            iceTransportPolicy: state.config.forceRelay ? "relay" : "all",
            iceServers: state.config.iceServers
        });

        state.peers.set(key, peer);
        peer.replayCandidates = [];
        peer.relayFallbackTimer = window.setTimeout(() => {
            if (state.peers.get(key) === peer && peer.connectionState !== "connected") {
                activateMediaRelayForPeer(key);
            }
        }, RELAY_FALLBACK_DELAY_MS);

        const tracks = state.localStream?.getTracks() || [];
        for (const track of tracks) {
            const sender = peer.addTrack(track, state.localStream);
            if (track.kind === "audio") peer._courseGuardMicrophoneSender = sender;
            if (track.kind === "video") peer._courseGuardCameraSender = sender;
        }

        if (shouldInitiateOffer(key)) {
            if (!peer._courseGuardMicrophoneSender)
                peer._courseGuardMicrophoneSender = peer.addTransceiver("audio", { direction: "sendrecv" }).sender;
            if (!peer._courseGuardCameraSender)
                peer._courseGuardCameraSender = peer.addTransceiver("video", { direction: "sendrecv", streams: [state.localStream] }).sender;
        }

        if (isTeacher() && state.screenSharing && state.screenTrack && state.screenStream) {
            peer._courseGuardScreenSender = peer.addTrack(state.screenTrack, state.screenStream);
        }

        peer.onicecandidate = (event) => {
            if (event.candidate) {
                const candidate = minimizeIceCandidate(event.candidate);
                if (peer.replayCandidates.length < MAX_REPLAY_CANDIDATES)
                    peer.replayCandidates.push(candidate);
                void state.signaling?.send("ice-candidate", candidate, key).catch(error =>
                    post("log", { message: `ICE send failed for ${key}: ${error.message}` }));
            }
        };

        peer.onnegotiationneeded = async () => {
            if (!shouldInitiateOffer(key) || peer.signalingState !== "stable") return;

            try {
                await makeOffer(key);
            } catch (err) {
                post("log", { message: `Renegotiation error for ${key}: ${err.message}` });
            }
        };

        peer.ontrack = (event) => {
            const participant = state.participants.get(key) || {
                id: key,
                role: "remote",
                displayName: key,
                cameraEnabled: true,
                micEnabled: true
            };
            if (event.track.kind === "audio") {
                attachRemoteAudio(key, event.track);
            } else {
                const stream = event.streams[0] || new MediaStream([event.track]);
                if (isScreenTrackEvent(key, participant, stream)) {
                    participant.screenStream = stream;
                    if (isRemoteScreenOwner(key) || state.pendingScreenShareOwnerId === key) {
                        state.screenStream = stream;
                        state.currentScreenShareOwnerId = key;
                        state.pendingScreenShareOwnerId = null;
                        post("screen-share-track-ready", { userId: key });
                        postState("screen-share-track-ready");
                    }
                } else {
                    participant.cameraStream = stream;
                    participant.stream = stream;
                }
            }
            state.participants.set(key, participant);

            renderLayout();
        };

        peer.onconnectionstatechange = () => {
            const status = peer.connectionState;
            const participant = state.participants.get(key);
            if (participant) participant.connectionState = status;
            post("peer-state", { userId: key, state: status });
            if (status === "connected") {
                window.clearTimeout(peer.connectTimer);
                window.clearTimeout(peer.relayFallbackTimer);
                peer._courseGuardIceRestartCount = 0;
                deactivateMediaRelayForPeer(key);
                void limitCameraBitrate(peer, key);
                void reportPeerStats(key, peer, status);
                window.setTimeout(() => {
                    if (state.peers.get(key) === peer && peer.connectionState === "connected") {
                        void reportPeerStats(key, peer, "connected-followup");
                    }
                }, 5000);
            } else if (status === "failed" || status === "disconnected") {
                if (status === "failed") {
                    window.clearTimeout(peer.relayFallbackTimer);
                    activateMediaRelayForPeer(key);
                    void reportPeerStats(key, peer, status);
                }
                watchPeerConnection(key, peer, OFFER_RETRY_MS);
            }
            renderLayout();
        };

        return peer;
    }

    async function reportPeerStats(key, peer, status) {
        if (typeof peer.getStats !== "function") return;
        try {
            const stats = await peer.getStats();
            const rows = [...stats.values()];
            const transport = rows.find((row) => row.type === "transport" && row.selectedCandidatePairId);
            const pair = transport && stats.get(transport.selectedCandidatePairId);
            const local = pair && stats.get(pair.localCandidateId);
            const remote = pair && stats.get(pair.remoteCandidateId);
            const inbound = rows.filter((row) => row.type === "inbound-rtp");
            const audioBytes = inbound.filter((row) => row.kind === "audio").reduce((sum, row) => sum + (row.bytesReceived || 0), 0);
            const video = inbound.filter((row) => row.kind === "video");
            const videoBytes = video.reduce((sum, row) => sum + (row.bytesReceived || 0), 0);
            const decodedFrames = video.reduce((sum, row) => sum + (row.framesDecoded || 0), 0);
            const rttMs = typeof pair?.currentRoundTripTime === "number" ? Math.round(pair.currentRoundTripTime * 1000) : -1;
            const localType = local?.candidateType || "none";
            if (status === "connected" || status === "connected-followup") {
                state.lastPeerRoute = localType === "relay" || remote?.candidateType === "relay" ? "TURN Relay" : "WebRTC P2P";
                if (rttMs >= 0) state.lastPeerRttMs = rttMs;
                updateMeetDock();
            }
            post("log", {
                message: `WebRTC peer=${key} state=${status} route=${localType}/${remote?.candidateType || "none"} rttMs=${rttMs} audioBytes=${audioBytes} videoBytes=${videoBytes} decodedFrames=${decodedFrames}`
            });
        } catch {
            // The browser can reject getStats while a connection is closing.
        }
    }

    function watchPeerConnection(key, peer, timeout) {
        if (peer.connectionState === "connected") return;
        if (!shouldInitiateOffer(key)) {
            if (peer.connectionState === "failed") {
                activateMediaRelayForPeer(key);
            }
            return;
        }
        const attempts = peer._courseGuardIceRestartCount || 0;
        if (attempts >= MAX_ICE_RESTARTS) {
            if (peer.connectionState === "failed") {
                activateMediaRelayForPeer(key);
            }
            return;
        }
        window.clearTimeout(peer.connectTimer);
        peer.connectTimer = window.setTimeout(() => {
            if (state.peers.get(key) !== peer || peer.connectionState === "connected") return;
            const currentAttempts = peer._courseGuardIceRestartCount || 0;
            if (currentAttempts >= MAX_ICE_RESTARTS) {
                if (peer.connectionState === "failed") activateMediaRelayForPeer(key);
                return;
            }
            if (peer.signalingState !== "stable") {
                watchPeerConnection(key, peer, OFFER_RETRY_MS);
                return;
            }
            peer._courseGuardIceRestartCount = currentAttempts + 1;
            peer.restartIce();
            void makeOffer(key).catch(error => post("log", { message: `ICE restart failed for ${key}: ${error.message}` }));
        }, timeout);
    }

    function activateMediaRelayForPeer(peerId) {
        const key = makePeerKey(peerId);
        if (!state.started || state.relayPeers.has(key)) return;
        state.relayPeers.add(key);
        void state.signaling?.send("media-relay-start", {}, key);
        post("log", { message: `Kích hoạt WebSocket Media Relay Fallback cho peer ${key}` });
        ensureRelayCaptureLoop();
        renderLayout();
    }

    function deactivateMediaRelayForPeer(peerId, notify = true) {
        const key = makePeerKey(peerId);
        const existed = state.relayPeers.delete(key);
        const tile = state.tileCache.get(key);
        if (tile) {
            tile.classList.remove("relay-active");
            const img = tile.querySelector(".relay-video");
            if (img) {
                if (typeof img.removeAttribute === "function") img.removeAttribute("src");
                else img.src = "";
            }
        }
        if (existed && notify) {
            void state.signaling?.send("media-relay-stop", {}, key);
        }
        if (state.relayPeers.size === 0) {
            stopRelayCaptureLoop();
        }
        updateMeetDock();
    }

    function ensureRelayCaptureLoop() {
        if (!state.relayVideoTimer && typeof window?.setInterval === "function") {
            state.relayVideoTimer = window.setInterval(() => {
                if (!state.started || state.relayPeers.size === 0 || !state.cameraEnabled || !state.localCameraTrack) {
                    return;
                }
                const dataUrl = captureLocalFrameDataUrl();
                if (!dataUrl) return;
                for (const peerKey of state.relayPeers) {
                    void state.signaling?.send("media-relay-video", { f: dataUrl }, peerKey);
                }
            }, RELAY_VIDEO_INTERVAL_MS);
        }

        ensureRelayAudioCapture();
    }

    function stopRelayAudioCapture() {
        if (state.relayAudioProcessor) {
            try { state.relayAudioProcessor.disconnect(); } catch { }
            state.relayAudioProcessor.onaudioprocess = null;
            state.relayAudioProcessor = null;
        }
        if (state.relayAudioSource) {
            try { state.relayAudioSource.disconnect(); } catch { }
            state.relayAudioSource = null;
        }
        if (state.relayAudioCtx) {
            try { void state.relayAudioCtx.close?.(); } catch { }
            state.relayAudioCtx = null;
        }
        state.relayAudioTrackId = null;
    }

    function ensureRelayAudioCapture() {
        if (!state.started || state.relayPeers.size === 0 || !state.localAudioTrack) {
            return;
        }
        const trackId = state.localAudioTrack.id || "audio-0";
        if (state.relayAudioProcessor && state.relayAudioTrackId === trackId) {
            return;
        }
        stopRelayAudioCapture();

        const AudioCtx = window?.AudioContext || window?.webkitAudioContext;
        if (typeof AudioCtx !== "function") return;
        try {
            const ctx = new AudioCtx({ sampleRate: 16000 });
            const source = ctx.createMediaStreamSource(new MediaStream([state.localAudioTrack]));
            const processor = ctx.createScriptProcessor(4096, 1, 1);
            processor.onaudioprocess = (event) => {
                if (!state.started || state.relayPeers.size === 0 || !state.micEnabled) return;
                const input = event.inputBuffer.getChannelData(0);
                const bytes = new Uint8Array(input.length * 2);
                const view = new DataView(bytes.buffer);
                for (let i = 0; i < input.length; i++) {
                    const s = Math.max(-1, Math.min(1, input[i]));
                    view.setInt16(i * 2, s < 0 ? s * 0x8000 : s * 0x7fff, true);
                }
                let binary = "";
                for (let i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
                const base64 = btoa(binary);
                const sr = ctx.sampleRate || 16000;
                for (const peerKey of state.relayPeers) {
                    void state.signaling?.send("media-relay-audio", { a: base64, sr }, peerKey);
                }
            };
            source.connect(processor);
            processor.connect(ctx.destination);
            state.relayAudioCtx = ctx;
            state.relayAudioSource = source;
            state.relayAudioProcessor = processor;
            state.relayAudioTrackId = trackId;
        } catch {
            stopRelayAudioCapture();
        }
    }

    function stopRelayCaptureLoop() {
        if (state.relayVideoTimer !== null) {
            window.clearInterval(state.relayVideoTimer);
            state.relayVideoTimer = null;
        }
        if (state.relayVideoSource) {
            state.relayVideoSource.srcObject = null;
            state.relayVideoSource = null;
        }
        state.relayCanvas = null;
        stopRelayAudioCapture();
    }

    function captureLocalFrameDataUrl() {
        if (!state.localStream || typeof document?.createElement !== "function") return null;
        try {
            const localKey = makePeerKey(state.config?.userId || "local");
            const localTileVideo = state.tileCache.get(localKey)?.querySelector?.("video");
            let video = null;
            if (localTileVideo
                && (localTileVideo.readyState === undefined || localTileVideo.readyState >= 2)
                && (localTileVideo.videoWidth === undefined || localTileVideo.videoWidth > 0)) {
                video = localTileVideo;
            } else {
                if (!state.relayVideoSource) {
                    const v = document.createElement("video");
                    v.muted = true;
                    v.playsInline = true;
                    v.autoplay = true;
                    state.relayVideoSource = v;
                }
                if (state.relayVideoSource.srcObject !== state.localStream) {
                    state.relayVideoSource.srcObject = state.localStream;
                    void state.relayVideoSource.play?.()?.catch?.(() => { });
                }
                video = state.relayVideoSource;
            }
            if (!video || (video.readyState !== undefined && video.readyState < 2)) return null;
            if (!state.relayCanvas) {
                const c = document.createElement("canvas");
                c.width = 320;
                c.height = 180;
                state.relayCanvas = c;
            }
            const ctx = state.relayCanvas.getContext?.("2d");
            if (!ctx) return null;
            ctx.drawImage(video, 0, 0, state.relayCanvas.width, state.relayCanvas.height);
            return state.relayCanvas.toDataURL("image/jpeg", 0.45);
        } catch {
            return null;
        }
    }

    function playRelayedAudioChunk(senderId, payload) {
        if (!payload?.a) return;
        const AudioCtx = window?.AudioContext || window?.webkitAudioContext;
        if (typeof AudioCtx !== "function") return;
        try {
            if (!state.relayPlaybackCtx) {
                state.relayPlaybackCtx = new AudioCtx();
            }
            const ctx = state.relayPlaybackCtx;
            if (ctx.state === "suspended") void ctx.resume?.();
            const binary = atob(payload.a);
            const bytes = new Uint8Array(binary.length);
            for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
            const sampleCount = Math.floor(bytes.length / 2);
            if (sampleCount === 0) return;
            const sr = Number.isFinite(payload.sr) && payload.sr >= 8000 ? payload.sr : 16000;
            const buffer = ctx.createBuffer(1, sampleCount, sr);
            const channel = buffer.getChannelData(0);
            const view = new DataView(bytes.buffer);
            for (let i = 0; i < sampleCount; i++) {
                channel[i] = view.getInt16(i * 2, true) / 32768;
            }
            const source = ctx.createBufferSource();
            source.buffer = buffer;
            source.connect(ctx.destination);
            const prevCursor = state.relayPlayCursor.get(senderId) || 0;
            const startAt = Math.max(ctx.currentTime + 0.02, prevCursor);
            source.start(startAt);
            state.relayPlayCursor.set(senderId, startAt + buffer.duration);
        } catch { }
    }

    async function replayDescription(key, peer, type, description) {
        const candidates = peer.replayCandidates.slice();
        await state.signaling?.send(type, description, key);
        for (const candidate of candidates)
            await state.signaling?.send("ice-candidate", candidate, key);
    }

    function retryOffer(key, peer, pending) {
        peer.offerTimer = window.setTimeout(async () => {
            if (state.peers.get(key) !== peer || peer.pendingOffer !== pending
                || peer.signalingState !== "have-local-offer") return;
            if (pending.retries >= MAX_OFFER_RETRIES) {
                const participant = state.participants.get(key);
                if (participant && peer.connectionState !== "connected") {
                    participant.connectionState = "failed";
                    renderLayout();
                }
                return;
            }
            pending.retries++;
            try {
                await replayDescription(key, peer, "offer", pending.description);
            } catch (error) {
                post("log", { message: `Offer retry failed for ${key}: ${error.message}` });
            }
            if (state.peers.get(key) === peer && peer.pendingOffer === pending)
                retryOffer(key, peer, pending);
        }, OFFER_RETRY_MS);
    }

    async function limitCameraBitrate(peer, key) {
        const sender = peer._courseGuardCameraSender;
        if (!sender?.getParameters || !sender.setParameters) return;
        try {
            const parameters = sender.getParameters();
            if (!parameters.encodings?.length) return;
            const encoding = parameters.encodings[0];
            encoding.maxBitrate = CAMERA_MAX_BITRATE;
            encoding.maxFramerate = 20;
            const capture = sender.track?.getSettings?.();
            if (capture?.width && capture.height)
                encoding.scaleResolutionDownBy = Math.max(1, capture.width / 640, capture.height / 360);
            await sender.setParameters(parameters);
        } catch (error) {
            post("log", { message: `Không đặt được giới hạn camera cho ${key}: ${error.message}` });
        }
    }

    function isScreenTrackEvent(peerId, participant, stream) {
        if (!state.screenSharing && !state.pendingScreenShareOwnerId && !state.currentScreenShareOwnerId) {
            return false;
        }

        if (state.pendingScreenShareOwnerId === peerId || isRemoteScreenOwner(peerId)) {
            // The presenter announces the id of the stream it shares; the track arrives in a stream
            // with that id. Guessing from "already has a camera" misfiles the screen as the camera
            // when the presenter has no camera.
            if (state.screenShareStreamId && stream?.id) {
                return stream.id === state.screenShareStreamId;
            }
            return !!participant?.cameraStream;
        }

        return false;
    }

    function minimizeIceCandidate(candidate) {
        const json = candidate.toJSON();
        return {
            candidate: json.candidate,
            sdpMid: json.sdpMid,
            sdpMLineIndex: json.sdpMLineIndex,
            usernameFragment: json.usernameFragment
        };
    }

    function upsertRemoteParticipant(row) {
        const participant = normalizeParticipant(row);
        const existing = state.participants.get(participant.id);
        state.participants.set(participant.id, {
            ...existing,
            ...participant,
            cameraEnabled: participant.cameraEnabled ?? existing?.cameraEnabled ?? true,
            micEnabled: participant.micEnabled ?? existing?.micEnabled ?? true,
            handRaised: participant.handRaised ?? existing?.handRaised ?? false,
            cameraStream: existing?.cameraStream || existing?.stream || null,
            screenStream: existing?.screenStream || null,
            stream: existing?.stream || null
        });
        if (!existing || existing.role !== participant.role || existing.displayName !== participant.displayName
            || (participant.cameraEnabled !== undefined && existing.cameraEnabled !== participant.cameraEnabled)
            || (participant.handRaised !== undefined && existing.handRaised !== participant.handRaised)) renderLayout();
        return participant;
    }

    async function addIceCandidateOrQueue(peerId, candidatePayload) {
        const key = makePeerKey(peerId);
        const peer = createPeerConnection(key);
        if (!peer.remoteDescription) {
            queueIceCandidate(key, candidatePayload);
            return;
        }

        await addIceCandidateSafely(key, peer, candidatePayload);
    }

    function queueIceCandidate(key, candidatePayload) {
        const queue = state.pendingIceCandidates.get(key) || [];
        if (queue.length >= MAX_REPLAY_CANDIDATES || queue.some(candidate =>
            candidate.candidate === candidatePayload.candidate && candidate.sdpMid === candidatePayload.sdpMid)) return;
        queue.push(candidatePayload);
        state.pendingIceCandidates.set(key, queue);
    }

    // A candidate can lose its remote description while being added (a renegotiation rolled it
    // back): keep it for the next description instead of failing. Any other rejection only means
    // this one candidate is unusable (e.g. from an older offer); ICE carries on with the rest, so it
    // is logged rather than shown to the user as a classroom error.
    async function addIceCandidateSafely(key, peer, candidatePayload) {
        try {
            await peer.addIceCandidate(new RTCIceCandidate(candidatePayload));
        } catch (error) {
            if (state.peers.get(key) !== peer) return;
            if (!peer.remoteDescription) {
                queueIceCandidate(key, candidatePayload);
                return;
            }
            post("log", { message: `Skipped ICE candidate from ${key}: ${error?.message || error}` });
        }
    }

    async function flushPendingIceCandidates(peerId) {
        const key = makePeerKey(peerId);
        const peer = state.peers.get(key);
        const queue = state.pendingIceCandidates.get(key);
        if (!peer || !peer.remoteDescription || !queue?.length) {
            return;
        }

        state.pendingIceCandidates.delete(key);
        for (const candidatePayload of queue) {
            await addIceCandidateSafely(key, peer, candidatePayload);
        }
    }

    async function makeOffer(peerId) {
        const key = makePeerKey(peerId);
        if (state.makingOffers.has(key)) return;
        state.makingOffers.add(key);

        try {
            const peer = createPeerConnection(key);
            if (peer.signalingState !== "stable") return;
            const offer = await peer.createOffer();
            peer.replayCandidates = [];
            await peer.setLocalDescription(offer);
            if (state.peers.get(key) !== peer || peer.signalingState !== "have-local-offer") return;
            const description = {
                type: peer.localDescription.type,
                sdp: peer.localDescription.sdp
            };
            const pending = { description, retries: 0 };
            peer.pendingOffer = pending;
            retryOffer(key, peer, pending);
            await state.signaling?.send("offer", description, key);
        } finally {
            state.makingOffers.delete(key);
        }
    }

    function shouldInitiateOffer(peerId) {
        if (isTeacher()) return true;
        const participant = state.participants.get(makePeerKey(peerId));
        return participant?.role === STUDENT_ROLE
            && String(state.config.userId) < String(peerId);
    }

    function shouldSendOffer(participantId) {
        if (!shouldInitiateOffer(participantId)) return false;

        const peer = state.peers.get(makePeerKey(participantId));
        if (!peer) {
            return true;
        }

        return peer.signalingState === "stable"
            && peer.connectionState !== "connected"
            && peer.connectionState !== "completed";
    }

    function handleSignal(row) {
        // Preserve SDP/ICE order for one peer without blocking everybody else joining.
        const key = String(row.sender_id);
        const previous = state.signalChains.get(key) || Promise.resolve();
        const run = previous.then(() => processSignal(row));
        state.signalChains.set(key, run);
        void run.finally(() => {
            if (state.signalChains.get(key) === run) state.signalChains.delete(key);
        }).catch(() => { });
        return run;
    }

    async function processSignal(row) {
        try {
            const type = row.signal_type;
            const senderId = String(row.sender_id);
            if (!state.config || senderId === state.config.userId) return;

            const epoch = row.connection_epoch;
            if (Number.isSafeInteger(epoch) && epoch > 0) {
                const previous = state.remoteConnections.get(senderId);
                if (previous && (epoch < previous.epoch || (epoch === previous.epoch && previous.left))) return;
                if (previous && epoch > previous.epoch && type !== "participant-leave") {
                    closePeer(senderId, false);
                    const participant = state.participants.get(senderId);
                    if (participant) participant.hasAnnouncedPresence = false;
                }
                state.remoteConnections.set(senderId, { epoch, left: type === "participant-leave" });
            }

            if (type === "media-relay-start") {
                state.relayPeers.add(senderId);
                ensureRelayCaptureLoop();
                renderLayout();
                return;
            }

            if (type === "media-relay-stop") {
                deactivateMediaRelayForPeer(senderId, false);
                renderLayout();
                return;
            }

            if (type === "media-relay-video") {
                state.relayPeers.add(senderId);
                const tile = state.tileCache.get(makePeerKey(senderId));
                const frame = row.payload?.f;
                if (tile && typeof frame === "string" && frame.startsWith("data:image/")) {
                    const img = tile.querySelector(".relay-video");
                    if (img) img.src = frame;
                    tile.classList.add("relay-active");
                    tile.classList.remove("video-waiting", "video-interrupted");
                }
                updateMeetDock();
                return;
            }

            if (type === "media-relay-audio") {
                playRelayedAudioChunk(senderId, row.payload);
                return;
            }

            if (type === "participant-join") {
                await handleParticipantJoin(row);
                return;
            }

            if (type === "participant-leave") {
                closePeer(senderId, true);
                post("participant-left", { userId: senderId });
                return;
            }

            if (type === "media-state") {
                updateParticipantMedia(senderId, row.payload || {});
                return;
            }

            if (type === "hand-state") {
                const before = state.participants.get(senderId)?.handRaised === true;
                const participant = upsertRemoteParticipant(row);
                const raised = row.payload?.h === 1;
                if (raised !== before) {
                    post("hand-state", { userId: senderId, displayName: participant.displayName, role: participant.role, raised });
                }
                return;
            }

            if (type === "screen-share-state") {
                const senderRole = String(row.sender_role || row.payload?.r || "").toLowerCase();
                if (senderRole && senderRole !== TEACHER_ROLE) return;
                state.screenSharing = !!row.payload?.sharing;
                state.currentScreenShareOwnerId = state.screenSharing ? senderId : null;
                state.screenShareStreamId = state.screenSharing ? (row.payload?.streamId || null) : null;
                if (state.screenSharing) {
                    state.pendingScreenShareOwnerId = senderId;
                    const hasScreenStream = syncRemoteScreenStream(senderId);
                    post("screen-share-loading", { userId: senderId });
                    postState("screen-share-loading");
                    if (hasScreenStream) {
                        state.pendingScreenShareOwnerId = null;
                        post("screen-share-track-ready", { userId: senderId });
                        postState("screen-share-track-ready");
                    }
                } else {
                    state.pendingScreenShareOwnerId = null;
                    state.screenStream = null;
                }
                post(state.screenSharing ? "screen-share-started" : "screen-share-stopped", { userId: senderId });
                renderLayout();
                return;
            }

            if (type === "teacher-mute" && isStudent()) {
                await setMicEnabled(false, true);
                post("teacher-muted-you", { teacherId: senderId });
                return;
            }

            if (type === "teacher-kick" && isStudent()) {
                post("kicked", { teacherId: senderId });
                await cleanup(true);
                return;
            }

            if (type === "room-full") {
                post("room-full", { reason: "Lớp học đã đủ số lượng tối đa" });
                postState("room-full", "Lớp học đã đủ số lượng tối đa");
                await cleanup(false, false);
                return;
            }

            if (type === "offer") {
                upsertRemoteParticipant(row);
                const peer = createPeerConnection(senderId);
                if (peer.signalingState === "stable" && peer.answeredOffer?.sdp === row.payload.sdp) {
                    await replayDescription(senderId, peer, "answer", peer.answeredOffer.answer);
                    return;
                }
                const isPolite = !shouldInitiateOffer(senderId);
                const offerCollision = state.makingOffers.has(makePeerKey(senderId)) || peer.signalingState !== "stable";

                if (offerCollision && !isPolite) {
                    post("log", { message: `Ignoring colliding offer from ${senderId} (impolite peer)` });
                    return;
                }

                if (offerCollision && isPolite) {
                    window.clearTimeout(peer.offerTimer);
                    peer.pendingOffer = null;
                    await peer.setLocalDescription({ type: "rollback" });
                }

                peer.replayCandidates = [];
                await peer.setRemoteDescription(new RTCSessionDescription(row.payload));
                if (!peer._courseGuardMicrophoneSender) {
                    const microphone = peer.getTransceivers().find(item => item.receiver.track.kind === "audio");
                    if (microphone) {
                        microphone.direction = "sendrecv";
                        peer._courseGuardMicrophoneSender = microphone.sender;
                    }
                }
                if (!peer._courseGuardCameraSender) {
                    const camera = peer.getTransceivers?.().find(item => item.receiver.track.kind === "video");
                    if (camera) {
                        camera.direction = "sendrecv";
                        peer._courseGuardCameraSender = camera.sender;
                        camera.sender.setStreams(state.localStream);
                    }
                }
                await flushPendingIceCandidates(senderId);
                const answer = await peer.createAnswer();
                await peer.setLocalDescription(answer);
                const answerPayload = {
                    type: peer.localDescription.type,
                    sdp: peer.localDescription.sdp
                };
                peer.answeredOffer = { sdp: row.payload.sdp, answer: answerPayload };
                await state.signaling?.send("answer", answerPayload, senderId);
                return;
            }

            if (type === "answer") {
                upsertRemoteParticipant(row);
                const peer = state.peers.get(senderId);
                if (peer?.signalingState === "have-local-offer") {
                    await peer.setRemoteDescription(new RTCSessionDescription(row.payload));
                    window.clearTimeout(peer.offerTimer);
                    peer.pendingOffer = null;
                    await flushPendingIceCandidates(senderId);
                    watchPeerConnection(senderId, peer, ICE_CONNECT_TIMEOUT_MS);
                }
                return;
            }

            if (type === "ice-candidate") {
                upsertRemoteParticipant(row);
                await addIceCandidateOrQueue(senderId, row.payload);
            }
        } catch (error) {
            const key = String(row.sender_id);
            const participant = state.participants.get(key);
            if ((row.signal_type === "offer" || row.signal_type === "answer")
                && participant && state.peers.get(key)?.connectionState !== "connected") {
                participant.connectionState = "failed";
                renderLayout();
            }
            post("log", { message: `Lỗi tín hiệu WebRTC của ${row.sender_id}: ${error?.message || error}` });
        }
    }

    async function handleParticipantJoin(row) {
        const participant = normalizeParticipant(row);
        const currentStudents = [...state.participants.values()].filter((item) => item.role === STUDENT_ROLE).length;

        if (isTeacher() && participant.role === STUDENT_ROLE && !state.participants.has(participant.id) && currentStudents >= MAX_STUDENTS) {
            await state.signaling?.send("room-full", { reason: "full" }, participant.id);
            post("room-full-sent", { userId: participant.id });
            return;
        }

        const isNewParticipant = !state.participants.get(participant.id)?.hasAnnouncedPresence;
        const handWasRaised = state.participants.get(participant.id)?.handRaised === true;
        upsertRemoteParticipant(row);
        state.participants.get(participant.id).hasAnnouncedPresence = true;
        // A presence re-announce carries the hand too (e.g. the teacher reconnected meanwhile).
        if (participant.handRaised === true && !handWasRaised) {
            post("hand-state", { userId: participant.id, displayName: participant.displayName, role: participant.role, raised: true });
        }
        if (isNewParticipant) {
            post("participant-joined", {
                userId: participant.id,
                role: participant.role,
                displayName: participant.displayName
            });
        }

        if (isNewParticipant) {
            await state.signaling?.send("participant-join", compactParticipantPayload(), participant.id);
        }
        if (shouldSendOffer(participant.id)) {
            await makeOffer(participant.id);
        }
    }

    function updateParticipantMedia(peerId, payload) {
        const key = makePeerKey(peerId);
        const participant = state.participants.get(key);
        if (!participant) return;

        if (payload.c !== undefined) participant.cameraEnabled = payload.c === 1 || payload.c === true;
        if (payload.m !== undefined) participant.micEnabled = payload.m === 1 || payload.m === true;
        post("participant-media-state", {
            userId: key,
            cameraEnabled: participant.cameraEnabled,
            micEnabled: participant.micEnabled
        });
        renderLayout();
    }

    async function setMicEnabled(enabled, fromTeacher = false) {
        const stream = state.localStream;
        if (!stream) return;

        const request = ++state.micRequest;
        let track = state.localAudioTrack;
        if (track?.readyState === "ended") {
            stream.removeTrack(track);
            state.localAudioTrack = track = null;
        }
        if (enabled && !track) {
            track = await requestMicrophoneTrack();
            if (state.localStream !== stream || state.micRequest !== request) {
                track?.stop();
                return;
            }
            if (track) {
                stream.addTrack(track);
                state.localAudioTrack = track;
                watchMicrophoneTrack(track);
            }
        }

        state.micEnabled = !!enabled && !!track;
        if (track) {
            track.enabled = state.micEnabled;
            const replacements = [...state.peers.values()]
                .map(peer => peer._courseGuardMicrophoneSender)
                .filter(sender => sender && sender.track !== track)
                .map(sender => sender.replaceTrack(track));
            const results = await Promise.allSettled(replacements);
            if (results.some(result => result.status === "rejected"))
                post("log", { message: "Không kết nối được mic với một hoặc nhiều người trong lớp." });
        }
        if (state.localStream !== stream || state.micRequest !== request) return;
        if (state.micEnabled && state.relayPeers.size > 0) {
            ensureRelayAudioCapture();
        }
        updateMeetDock();
        post("mic-state", { enabled: state.micEnabled, unavailable: !!enabled && !track, fromTeacher });
        await state.signaling?.send("media-state", { m: state.micEnabled ? 1 : 0, c: state.cameraEnabled ? 1 : 0 });
    }

    async function setCameraEnabled(enabled) {
        const stream = state.localStream;
        if (!stream) return;

        const request = (state.cameraRequest || 0) + 1;
        state.cameraRequest = request;
        let track = state.localCameraTrack;
        if (enabled && !track) {
            track = await requestCameraTrack();
            if (state.localStream !== stream || state.cameraRequest !== request) {
                track?.stop();
                return;
            }
            if (track) stream.addTrack(track);
        } else if (!enabled && track) {
            stream.removeTrack(track);
            track.stop();
            track = null;
        }

        state.localCameraTrack = track;
        state.cameraEnabled = !!track;
        await Promise.allSettled([...state.peers.values()]
            .filter(peer => peer._courseGuardCameraSender)
            .map(peer => peer._courseGuardCameraSender.replaceTrack(track)));
        if (state.localStream !== stream || state.cameraRequest !== request) return;
        if (track) {
            for (const [key, peer] of state.peers)
                if (peer.connectionState === "connected") void limitCameraBitrate(peer, key);
            if (state.relayPeers.size > 0) ensureRelayCaptureLoop();
        }
        post("camera-state", { enabled: state.cameraEnabled });
        renderLayout();
        await state.signaling?.send("media-state", { m: state.micEnabled ? 1 : 0, c: state.cameraEnabled ? 1 : 0 });
    }

    async function setHandRaised(raised) {
        if (!isStudent()) return;
        state.handRaised = !!raised;
        renderLayout();
        await state.signaling?.send("hand-state", { h: state.handRaised ? 1 : 0 });
    }

    async function startScreenShare() {
        if (!isTeacher()) {
            post("screen-share-denied", { reason: "Chỉ giáo viên được chia sẻ màn hình." });
            return;
        }

        if (!state.started) await start();
        if (state.screenSharing) return;
        if (!navigator.mediaDevices?.getDisplayMedia) {
            throw new Error("WebView2 hiện tại không hỗ trợ chia sẻ màn hình.");
        }

        try {
            const displayStream = await navigator.mediaDevices.getDisplayMedia({
                video: {
                    frameRate: { ideal: 15, max: 24 },
                    width: { ideal: 1920 },
                    height: { ideal: 1080 }
                },
                audio: false
            });
            const screenTrack = displayStream.getVideoTracks()[0];
            if (!screenTrack) throw new Error("Không lấy được luồng màn hình để trình bày.");

            state.screenStream = displayStream;
            state.screenTrack = screenTrack;
            state.screenSharing = true;
            state.currentScreenShareOwnerId = state.config.userId;

            post("screen-share-connecting");
            postState("screen-share-connecting");

            const replaceTasks = [];
            for (const peer of state.peers.values()) {
                const sender = peer._courseGuardScreenSender;
                if (sender) {
                    replaceTasks.push(sender.replaceTrack(screenTrack));
                } else {
                    peer._courseGuardScreenSender = peer.addTrack(screenTrack, displayStream);
                }
            }
            const results = await Promise.allSettled(replaceTasks);
            const failed = results.find((item) => item.status === "rejected");
            if (failed) throw failed.reason;

            screenTrack.onended = () => void stopScreenShare();
            await state.signaling?.send("screen-share-state", { sharing: true, ownerId: state.config.userId, streamId: displayStream.id });
            post("screen-share-started");
            post("screen-share-track-ready", { userId: state.config.userId });
            postState("screen-share-started");
            renderLayout();
        } catch (error) {
            state.screenSharing = false;
            state.currentScreenShareOwnerId = null;
            state.screenTrack = null;
            state.screenStream = null;
            reportError(error, "Không thể trình bày màn hình qua WebRTC.");
            postState("screen-share-failed", error?.message || null);
        }
    }

    async function stopScreenShare() {
        if (!state.screenSharing && !state.screenTrack) return;

        const oldTrack = state.screenTrack;
        const oldStream = state.screenStream;
        state.screenSharing = false;
        state.currentScreenShareOwnerId = null;
        state.pendingScreenShareOwnerId = null;
        state.screenTrack = null;
        state.screenStream = null;

        if (oldTrack) {
            oldTrack.onended = null;
            oldTrack.stop();
        }
        for (const track of oldStream?.getTracks() || []) {
            if (track !== oldTrack) track.stop();
        }

        const replaceTasks = [];
        for (const peer of state.peers.values()) {
            const sender = peer._courseGuardScreenSender;
            if (sender) replaceTasks.push(sender.replaceTrack(null));
        }
        await Promise.allSettled(replaceTasks);

        await state.signaling?.send("screen-share-state", { sharing: false });
        post("screen-share-stopped");
        postState("screen-share-stopped");
        renderLayout();
    }

    async function toggleScreenShare() {
        if (state.screenSharing) {
            await stopScreenShare();
        } else {
            await startScreenShare();
        }
    }

    function closePeer(peerId, removeParticipant) {
        const key = makePeerKey(peerId);
        const peer = state.peers.get(key);
        if (peer) {
            window.clearTimeout(peer.offerTimer);
            window.clearTimeout(peer.connectTimer);
            window.clearTimeout(peer.relayFallbackTimer);
            peer.onicecandidate = null;
            peer.ontrack = null;
            peer.onnegotiationneeded = null;
            peer.onconnectionstatechange = null;
            peer.close();
            state.peers.delete(key);
        }
        state.pendingIceCandidates.delete(key);
        deactivateMediaRelayForPeer(key, false);
        removeRemoteAudio(key);
        if (removeParticipant) {
            state.participants.delete(key);
        } else {
            const participant = state.participants.get(key);
            if (participant) {
                participant.stream = null;
                participant.connectionState = null;
                participant.cameraStream = null;
                participant.screenStream = null;
            }
        }
        removeTile(key);
        renderLayout();
    }

    async function cleanup(notify = true, markLeft = true) {
        state.micRequest++;
        try {
            if (notify && state.signaling && state.config) {
                await state.signaling.send("participant-leave", { n: state.config.displayName });
            }
        } catch {
            // Best-effort leave notification.
        }

        try {
            await stopScreenShare();
        } catch {
            // Continue cleanup even if replacing tracks fails.
        }

        for (const key of [...state.peers.keys()]) {
            closePeer(key, true);
        }

        for (const track of state.localStream?.getTracks() || []) {
            track.stop();
        }
        state.localStream = null;
        state.localCameraTrack = null;
        state.localAudioTrack = null;
        state.screenTrack = null;
        state.screenStream = null;
        stopRelayCaptureLoop();
        state.relayPeers.clear();
        state.relayPlayCursor.clear();
        if (state.relayPlaybackCtx) {
            try { void state.relayPlaybackCtx.close?.(); } catch { }
            state.relayPlaybackCtx = null;
        }
        state.participants.clear();
        state.remoteConnections.clear();
        state.signalChains.clear();
        state.pendingIceCandidates.clear();
        state.makingOffers.clear();
        state.peers.clear();
        state.announcedPeerIds.clear();
        for (const timer of state.presenceTimers) {
            window.clearTimeout(timer);
        }
        state.presenceTimers.length = 0;
        state.started = false;
        state.screenSharing = false;

        for (const tile of state.tileCache.values()) {
            const video = tile.querySelector("video");
            if (video) video.srcObject = null;
            tile.remove();
        }
        state.tileCache.clear();
        canvas?.classList.remove("has-filmstrip", "screen-share", "screen-share-mode", "pinned-layout");
        state.pinChosen = false;
        state.pinnedKey = null;
        state.effectivePinnedKey = null;
        state.screenShareShown = false;

        await state.signaling?.stop();
        state.signaling = null;

        if (markLeft) {
            postState("left");
            post("left");
        }
    }

    async function applyTeacherMute(studentId) {
        if (!isTeacher()) return;
        await state.signaling?.send("teacher-mute", {}, studentId);
    }

    async function kickByTeacher(studentId) {
        if (!isTeacher()) return;
        await state.signaling?.send("teacher-kick", {}, studentId);
        closePeer(studentId, true);
    }

    function setLayoutMode(mode) {
        state.screenSharing = mode === "screen-share" ? state.screenSharing : state.screenSharing;
        canvas?.classList.toggle("screen-share", mode === "screen-share" || state.screenSharing);
        renderLayout();
    }

    window.addEventListener("beforeunload", () => void cleanup(true, false));
    resumeAudioButton?.addEventListener("click", () => {
        for (const [key, output] of state.remoteAudio) {
            if (output.blocked) void playRemoteAudio(key, output);
        }
    });
    btnDockMic?.addEventListener("click", () => void setMicEnabled(!state.micEnabled));
    btnDockCam?.addEventListener("click", () => void setCameraEnabled(!state.cameraEnabled));
    btnDockHand?.addEventListener("click", () => void setHandRaised(!state.handRaised));
    btnDockScreen?.addEventListener("click", () => void toggleScreenShare());
    btnDockLeave?.addEventListener("click", () => post("meet-action", { action: "leave" }));
    btnCopyRoom?.addEventListener("click", () => {
        const roomCode = state.config?.sessionId ? String(state.config.sessionId) : "";
        if (!roomCode) return;
        try {
            void navigator.clipboard?.writeText?.(roomCode);
        } catch { }
        post("meet-action", { action: "copy-room", roomCode });
        if (btnCopyRoom) {
            btnCopyRoom.textContent = "Đã chép";
            window.setTimeout(() => { if (btnCopyRoom) btnCopyRoom.textContent = "Sao chép mã"; }, 1800);
        }
    });

    window.CourseGuardWebRtcClassroom = {
        start,
        cleanup,
        setMicEnabled,
        setCameraEnabled,
        startScreenShare,
        stopScreenShare,
        toggleScreenShare,
        setLayoutMode,
        applyTeacherMute,
        kickByTeacher,
        setHandRaised,
        togglePin
    };

    post("loaded");
})();
