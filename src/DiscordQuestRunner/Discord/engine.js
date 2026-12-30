// Derived from CompleteDiscordQuest by aamiaa (GPL-3.0):
// https://gist.github.com/aamiaa/204cd9d42013ded9faf646fae7f89fbb
// Modified December 2026: reworked to run one quest at a time under the control of the desktop app.
(() => {
	const version = 8;
	if (window.__questRunner?.version === version) return {ready: true, missing: []};
	window.__questRunner?.stop();
	if (typeof webpackChunkdiscord_app === "undefined") return {ready: false, missing: ["module loader"]};

	delete window.$;
	const wpRequire = webpackChunkdiscord_app.push([[Symbol()], {}, r => r]);
	webpackChunkdiscord_app.pop();
	const modules = Object.values(wpRequire?.c ?? {});

	const RunningGameStore = modules.find(x => x?.exports?.Ay?.getRunningGames)?.exports.Ay;
	const QuestsStore = modules.find(x => x?.exports?.A?.__proto__?.getQuest)?.exports.A;
	const FluxDispatcher = modules.find(x => x?.exports?.h?.__proto__?.flushWaitQueue)?.exports.h;
	const api = modules.find(x => x?.exports?.Bo?.get)?.exports.Bo;

	// Named so the app can say what a Discord update has changed.
	const missing = Object.entries({"game list": RunningGameStore, "quest list": QuestsStore, "event system": FluxDispatcher, "web requests": api})
		.filter(([, found]) => !found).map(([name]) => name);
	if (missing.length || !QuestsStore.quests?.size) return {ready: false, missing};

	const supportedTasks = ["WATCH_VIDEO", "PLAY_ON_DESKTOP", "WATCH_VIDEO_ON_MOBILE"];
	const tasksOf = quest => (quest.config.taskConfig ?? quest.config.taskConfigV2).tasks;
	const taskNameOf = quest => supportedTasks.find(x => tasksOf(quest)[x] != null) ?? null;
	const progressOf = (quest, taskName) => quest.userStatus?.progress?.[taskName]?.value ?? 0;
	const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
	const dialogs = () => [...document.querySelectorAll('[role="dialog"]')];
	const describe = e => e?.body?.message ?? e?.message ?? `HTTP ${e?.status ?? "error"}`;

	// While a quest runs, only the instance method is replaced. The prototype still gives the games that are really open.
	const realGame = () => Object.getPrototypeOf(RunningGameStore).getRunningGames?.call(RunningGameStore)
		.find(x => !x.isLauncher && !x.hidden)?.name ?? null;

	let job = null;
	let lastSeen = 0;

	// The app asks for the status every few seconds. If it goes away, nothing should keep running here.
	const appTimeout = 120 * 1000;
	function watchApp(job) {
		const timer = setInterval(() => {
			if (Date.now() - lastSeen > appTimeout && !job.finished && !job.error) {
				job.cancelled = true;
				job.cleanup();
			}
			if (job.finished || job.error || job.cancelled) clearInterval(timer);
		}, 10 * 1000);
	}

	async function watchVideo(quest, job) {
		const speed = 7;
		let completed = false;
		while (!job.cancelled) {
			await sleep(Math.min(speed, job.target - job.progress) * 1000);
			if (job.cancelled) return;

			const timestamp = job.progress + speed;
			const res = await api.post({url: `/quests/${quest.id}/video-progress`, body: {timestamp: Math.min(job.target, timestamp + Math.random())}});
			completed = res.body.completed_at != null;
			job.progress = Math.min(job.target, timestamp);
			if (timestamp >= job.target) break;
		}
		if (!completed && !job.cancelled) {
			await api.post({url: `/quests/${quest.id}/video-progress`, body: {timestamp: job.target}});
		}
		job.finished = true;
	}

	async function playGame(quest, job) {
		const applicationId = quest.config.application?.id ?? tasksOf(quest)[job.task].applications?.[0]?.id;
		const res = await api.get({url: `/applications/public?application_ids=${applicationId}`});
		if (job.cancelled) return;

		const appData = res.body[0];
		const exeName = appData.executables?.find(x => x.os === "win32")?.name?.replace(">", "") ?? appData.name.replace(/[\/\\:*?"<>|]/g, "");
		const pid = Math.floor(Math.random() * 30000) + 1000;
		const fakeGame = {
			cmdLine: `C:\\Program Files\\${appData.name}\\${exeName}`,
			exeName,
			exePath: `c:/program files/${appData.name.toLowerCase()}/${exeName}`,
			hidden: false,
			isLauncher: false,
			id: applicationId,
			name: appData.name,
			pid,
			pidPath: [pid],
			processName: appData.name,
			start: Date.now(),
		};

		const realGames = RunningGameStore.getRunningGames();
		const realGetRunningGames = RunningGameStore.getRunningGames;
		const realGetGameForPID = RunningGameStore.getGameForPID;
		const onHeartbeat = data => {
			const value = quest.config.configVersion === 1
				? data.userStatus?.streamProgressSeconds
				: data.userStatus?.progress?.[job.task]?.value;
			if (value == null || (data.questId && data.questId !== quest.id)) return;
			job.progress = Math.floor(value);
			if (job.progress >= job.target) {
				job.cleanup();
				job.finished = true;
			}
		};
		job.cleanup = () => {
			job.cleanup = () => {};
			RunningGameStore.getRunningGames = realGetRunningGames;
			RunningGameStore.getGameForPID = realGetGameForPID;
			FluxDispatcher.unsubscribe("QUESTS_SEND_HEARTBEAT_SUCCESS", onHeartbeat);
			const games = RunningGameStore.getRunningGames();
			FluxDispatcher.dispatch({type: "RUNNING_GAMES_CHANGE", removed: [fakeGame], added: games, games});
		};

		RunningGameStore.getRunningGames = () => [fakeGame];
		RunningGameStore.getGameForPID = x => x === pid ? fakeGame : undefined;
		FluxDispatcher.subscribe("QUESTS_SEND_HEARTBEAT_SUCCESS", onHeartbeat);
		FluxDispatcher.dispatch({type: "RUNNING_GAMES_CHANGE", removed: realGames, added: [fakeGame], games: [fakeGame]});
	}

	window.__questRunner = {
		version,

		list: () => [...QuestsStore.quests.values()].map(quest => {
			const task = taskNameOf(quest);
			const rewards = quest.config.rewardsConfig?.rewards ?? [];
			return {
				id: quest.id,
				name: quest.config.messages.questName,
				publisher: quest.config.messages.gamePublisher ?? null,
				image: quest.config.assets?.questBarHero ?? quest.config.assets?.hero ?? null,
				orbs: rewards.reduce((sum, r) => sum + (r.orbQuantity ?? 0), 0),
				reward: rewards.map(r => r.messages?.name).filter(Boolean).join(", "),
				task,
				target: task ? tasksOf(quest)[task].target : 0,
				progress: task ? progressOf(quest, task) : 0,
				enrolled: !!quest.userStatus?.enrolledAt,
				completed: !!quest.userStatus?.completedAt,
				claimed: !!quest.userStatus?.claimedAt,
				expiresAt: quest.config.expiresAt,
				claimBy: quest.config.rewardsConfig?.rewardsExpireAt ?? null,
				completedAt: quest.userStatus?.completedAt ?? null,
				claimedAt: quest.userStatus?.claimedAt ?? null,
			};
		}),

		run(id) {
			if (job && !job.finished && !job.error && !job.cancelled) throw new Error("A quest is already running");
			const quest = QuestsStore.quests.get(id);
			const task = quest && taskNameOf(quest);
			if (!task) throw new Error("Quest is missing or not supported");

			const current = job = {
				id, task, target: tasksOf(quest)[task].target, progress: progressOf(quest, task),
				finished: false, cancelled: false, error: null, cleanup: () => {},
			};
			lastSeen = Date.now();
			watchApp(current);
			(task === "PLAY_ON_DESKTOP" ? playGame : watchVideo)(quest, current).catch(e => {
				current.cleanup();
				current.error = describe(e);
			});
			return true;
		},

		status() {
			lastSeen = Date.now();
			return job && {id: job.id, progress: job.progress, target: job.target, finished: job.finished, cancelled: job.cancelled, error: job.error, realGame: realGame()};
		},

		realGame,

		// This copy runs next to the user's own Discord, which already shows notifications.
		quieten() {
			FluxDispatcher.dispatch({type: "NOTIFICATIONS_SET_DESKTOP_TYPE", desktopType: "NEVER"});
			return true;
		},

		// Ends the sign-in on Discord's side too, so it does not stay active on the account.
		signOut: () => api.post({url: "/auth/logout", body: {provider: null, voip_provider: null}}).then(() => true, () => false),

		suspendedUntil: () => QuestsStore.questAccessSuspendedUntil ?? null,

		show(id) {
			const tile = [...document.querySelectorAll(`[id="quest-tile-${CSS.escape(id)}"]`)].find(x => x.offsetHeight > 0);
			tile?.scrollIntoView({block: "center", behavior: "smooth"});
			tile?.animate([{boxShadow: "0 0 0 4px #5865f2"}, {boxShadow: "0 0 0 4px #5865f2", offset: 0.7}, {boxShadow: "0 0 0 4px transparent"}], {duration: 3000});
			return !!tile;
		},

		stop() {
			if (!job) return;
			job.cancelled = true;
			job.cleanup();
		},

		page: () => ({
			onQuestPage: location.pathname === "/quest-home" && !!document.querySelector('[id^="quest-tile-"]'),
			captcha: dialogs().some(d => /captcha|are you human/i.test(d.innerText))
				|| [...document.querySelectorAll("iframe")].some(f => /captcha/i.test(f.src + f.title) && f.getBoundingClientRect().height > 100 && getComputedStyle(f).visibility !== "hidden"),
			dialog: dialogs()[0]?.innerText.replace(/\s+/g, " ").slice(0, 200) ?? null,
		}),

		closeError() {
			const dialog = dialogs().find(d => /^\s*oops, something went wrong/i.test(d.innerText));
			const button = [...(dialog?.querySelectorAll("button") ?? [])].find(b => /^okay$/i.test(b.innerText?.trim() ?? ""));
			button?.click();
			return !!button;
		},

		closePlayer(id) {
			const name = QuestsStore.quests.get(id)?.config.messages.questName;
			const player = dialogs().find(d => name && d.querySelector("video") && d.innerText.includes(name));
			const button = [...(player?.querySelectorAll("button, [role=\"button\"]") ?? [])]
				.find(b => /^close$/i.test((b.innerText || b.getAttribute("aria-label") || "").trim()));
			button?.click();
			return !!button;
		},

		openQuestPage() {
			const link = document.querySelector('a[href="/quest-home"]');
			link?.click();
			return !!link;
		},

		accept(id) {
			const button = [...document.querySelectorAll(`[id="quest-tile-${CSS.escape(id)}"]`)]
				.flatMap(card => [...card.querySelectorAll('button, [role="button"]')])
				.find(b => /^(accept quest|watch\s+\d+\s*[sm])$/i.test(b.innerText?.trim() ?? ""));
			button?.scrollIntoView({block: "center"});
			button?.click();
			return !!button;
		},
	};
	return {ready: true, missing: []};
})()
