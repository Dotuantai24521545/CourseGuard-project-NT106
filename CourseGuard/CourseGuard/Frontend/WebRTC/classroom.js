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
    const MAX_OFFER_RETRIES = 3;
    const MAX_ICE_RESTARTS = 3;
    const MAX_REPLAY_CANDIDATES = 32;
    const TEACHER_ROLE = "teacher";
    const STUDENT_ROLE = "student";
    const SCREEN_KEY = "teacher-screen";
    const canvas = document.getElementById("mediaCanvas");
    const mainStage = document.getElementById("mainStage");
    const filmstrip = document.getElementById("filmstrip");
    const resumeAudioButton = document.getElementById("resumeAudio");

    const state = {
        config: null,
        signaling: null,
        started: false,
        starting: false,
        joinedAt: new Date().toISOString(),
        localStream: null,
        localCameraTrack: null,
        localAudioTrack: null,
        micRequest: 0,
        mediaGeneration: 0,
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
        makingOffers: new Set(),
        pendingIceCandidates: new Map(),
        signalChains: new Map(),
        remoteConnections: new Map(),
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

            placeholder = document.createElement("div");
            placeholder.className = "video-placeholder";

            const avatarCircle = document.createElement("div");
            avatarCircle.className = "avatar-circle";

            const avatarName = document.createElement("div");
            avatarName.className = "avatar-name";

            placeholder.append(avatarCircle, avatarName);

            const handBadge = document.createElement("div");
            handBadge.className = "hand-badge";
            handBadge.textContent = "✋ Giơ tay";

            const pinButton = document.createElement("button");
            pinButton.type = "button";
            pinButton.className = "pin-button";
            pinButton.addEventListener("click", (event) => {
                event?.stopPropagation?.();
                togglePin(tile.dataset.peerId);
            });
            // Bottom-right label with the account's role, so the teacher (and whose screen is
            // shown) is easy to tell apart from the students.
            const roleBadge = document.createElement("div");
            roleBadge.className = "role-badge";
            tile.append(video, placeholder, handBadge, pinButton, roleBadge);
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
            pinButton.textContent = options.pinned ? "📌 Bỏ ghim" : "📌 Ghim";
            pinButton.title = options.pinned ? "Bỏ ghim, trở về lưới" : "Ghim để phóng to";
        }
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
            muted: true,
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
    }

    async function start() {
        if (state.started || state.starting) return;
        state.starting = true;

        try {
            state.config = getConfig();
            state.joinedAt = new Date().toISOString();
            postState("requesting-device");
            if (!await startLocalMedia()) return;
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
                if (!state.started) return;
                state.remoteConnections.clear();
                for (const key of state.peers.keys()) closePeer(key, false);
                for (const participant of state.participants.values()) participant.hasAnnouncedPresence = false;
                announcePresence();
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
            const signaling = state.signaling;
            const generation = state.mediaGeneration;
            await signaling.start();
            if (generation !== state.mediaGeneration) {
                await signaling.stop();
                return;
            }

            state.started = true;
            const hasTurn = (state.config.iceServers || []).some((server) => {
                const urls = Array.isArray(server.urls) ? server.urls : [server.urls];
                return urls.some((u) => /^turns?:/i.test(String(u || "")));
            });
            if (state.config.iceFallbackWarning) {
                post("log", { message: state.config.iceFallbackWarning });
            } else if (!hasTurn) {
                post("log", { message: "Cảnh báo: Chưa cấu hình TURN server (chỉ dùng STUN). Hai máy khác mạng/NAT chặt có thể không gọi được." });
            }
            announcePresence();
            postState("started");
            post("started", { userId: state.config.userId, role: state.config.role });
            renderLayout();
        } catch (error) {
            reportError(error, "Không thể khởi tạo WebRTC.");
            await cleanup(false, false);
        } finally {
            state.starting = false;
        }
    }

    async function startLocalMedia() {
        if (!navigator.mediaDevices?.getUserMedia) {
            throw new Error("WebView2 hiện tại không hỗ trợ getUserMedia. Hãy cập nhật Microsoft Edge WebView2 Runtime.");
        }

        const generation = ++state.mediaGeneration;
        const stream = new MediaStream();
        const audioTrack = await requestMicrophoneTrack();
        if (generation !== state.mediaGeneration) {
            audioTrack?.stop();
            return false;
        }
        if (audioTrack) stream.addTrack(audioTrack);
        state.localStream = stream;
        const wantCamera = state.config.cameraEnabled !== false;
        const videoTrack = wantCamera ? await requestCameraTrack() : null;
        if (generation !== state.mediaGeneration) {
            videoTrack?.stop();
            return false;
        }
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
        return true;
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
                peer._courseGuardIceRestartCount = 0;
                void limitCameraBitrate(peer, key);
                void reportPeerStats(key, peer, status);
                window.setTimeout(() => {
                    if (state.peers.get(key) === peer && peer.connectionState === "connected") {
                        void reportPeerStats(key, peer, "connected-followup");
                    }
                }, 5000);
            } else if (status === "failed" || status === "disconnected") {
                if (status === "failed") void reportPeerStats(key, peer, status);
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
            if (state.peers.get(key) !== peer) return;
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
            post("log", {
                message: `WebRTC peer=${key} state=${status} route=${local?.candidateType || "none"}/${remote?.candidateType || "none"} rttMs=${rttMs} audioBytes=${audioBytes} videoBytes=${videoBytes} decodedFrames=${decodedFrames}`
            });
        } catch {
            // The browser can reject getStats while a connection is closing.
        }
    }

    function watchPeerConnection(key, peer, timeout) {
        if (!shouldInitiateOffer(key) || peer.connectionState === "connected") return;
        const attempts = peer._courseGuardIceRestartCount || 0;
        if (attempts >= MAX_ICE_RESTARTS) return;
        window.clearTimeout(peer.connectTimer);
        peer.connectTimer = window.setTimeout(() => {
            if (state.peers.get(key) !== peer || peer.connectionState === "connected") return;
            if ((peer._courseGuardIceRestartCount || 0) >= MAX_ICE_RESTARTS) return;
            if (peer.signalingState !== "stable") {
                watchPeerConnection(key, peer, OFFER_RETRY_MS);
                return;
            }
            peer._courseGuardIceRestartCount = (peer._courseGuardIceRestartCount || 0) + 1;
            // Retry this pair through TURN if the ordinary ICE attempts did not connect.
            if (peer._courseGuardIceRestartCount === MAX_ICE_RESTARTS
                && peer.getConfiguration?.().iceTransportPolicy === "all"
                && state.config.iceServers.some(server => server.username && server.credential
                    && server.urls.some(url => /^turns?:/i.test(url)))) {
                try {
                    peer.setConfiguration({ ...peer.getConfiguration(), iceTransportPolicy: "relay" });
                    post("log", { message: `WebRTC peer=${key} retry via TURN` });
                } catch (error) {
                    post("log", { message: `WebRTC peer=${key} TURN policy unavailable: ${error.name}` });
                }
            }
            peer.restartIce();
            void makeOffer(key).catch(error => post("log", { message: `ICE restart failed for ${key}: ${error.message}` }));
        }, timeout);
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
        if (queue.some(candidate =>
            candidate.candidate === candidatePayload.candidate && candidate.sdpMid === candidatePayload.sdpMid &&
            candidate.usernameFragment === candidatePayload.usernameFragment)) return;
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
            if (isTeacher() && state.screenSharing && state.screenTrack && state.screenStream) {
                await state.signaling?.send("screen-share-state", {
                    sharing: true, ownerId: state.config.userId, streamId: state.screenStream.id
                }, participant.id);
            }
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
            peer.onicecandidate = null;
            peer.ontrack = null;
            peer.onnegotiationneeded = null;
            peer.onconnectionstatechange = null;
            peer.close();
            state.peers.delete(key);
        }
        state.pendingIceCandidates.delete(key);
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
        state.mediaGeneration++;
        state.cameraRequest = (state.cameraRequest || 0) + 1;
        const stream = state.localStream;
        state.localStream = null;
        for (const track of stream?.getTracks() || []) track.stop();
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

        state.localCameraTrack = null;
        state.localAudioTrack = null;
        state.screenTrack = null;
        state.screenStream = null;
        state.participants.clear();
        state.remoteConnections.clear();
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
    resumeAudioButton.addEventListener("click", () => {
        for (const [key, output] of state.remoteAudio) {
            if (output.blocked) void playRemoteAudio(key, output);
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
