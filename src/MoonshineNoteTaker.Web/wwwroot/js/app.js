// Moonshine Note Taker — Browser UI

const editor = document.getElementById('transcript-editor');
const btnRecord = document.getElementById('btn-record');
const btnPlay = document.getElementById('btn-play');
const statusEl = document.getElementById('status');
const dropOverlay = document.getElementById('drop-overlay');
const importZone = document.getElementById('import-zone');
const fileInput = document.getElementById('file-input');

let isRecording = false;
let isPlaying = false;
let autoScroll = true;
let lastSpeakerIndex = null;

// ─── Settings Persistence ──────────────────────────────────────────

const settingsDefaults = {
    mic: true, system: false, echo: false, speakers: false, source: false, fontsize: '15'
};

function loadSettings() {
    try {
        const saved = JSON.parse(localStorage.getItem('moonshine-settings'));
        return saved ? { ...settingsDefaults, ...saved } : { ...settingsDefaults };
    } catch { return { ...settingsDefaults }; }
}

function saveSettings() {
    const s = {
        mic: document.getElementById('setting-mic').checked,
        system: document.getElementById('setting-system').checked,
        echo: document.getElementById('setting-echo').checked,
        speakers: document.getElementById('setting-speakers').checked,
        source: document.getElementById('setting-source').checked,
        fontsize: document.getElementById('setting-fontsize').value,
    };
    localStorage.setItem('moonshine-settings', JSON.stringify(s));
}

function applySettings(s) {
    document.getElementById('setting-mic').checked = s.mic;
    document.getElementById('setting-system').checked = s.system;
    document.getElementById('setting-echo').checked = s.echo;
    document.getElementById('setting-speakers').checked = s.speakers;
    document.getElementById('setting-source').checked = s.source;
    document.getElementById('setting-fontsize').value = s.fontsize;
    editor.style.fontSize = s.fontsize + 'px';
    if (s.source) editor.classList.add('show-source');
}

const settings = loadSettings();
applySettings(settings);

let showSpeakers = settings.speakers;
let showSource = settings.source;

// ─── SignalR Connection ─────────────────────────────────────────────

const connection = new signalR.HubConnectionBuilder()
    .withUrl('/hub/transcript')
    .withAutomaticReconnect()
    .build();

connection.on('TranscriptUpdate', (evt) => {
    logMsg('event', `TranscriptUpdate: ${evt.type} line=${evt.lineId} src=${evt.source} text="${evt.text?.substring(0, 60)}${evt.text?.length > 60 ? '...' : ''}"`);
    handleTranscriptEvent(evt);
});

connection.on('RecordingStarted', () => {
    logMsg('info', 'Recording started');
    importZone.classList.add('hidden');
    lastSpeakerIndex = null;
    isRecording = true;
    btnRecord.textContent = 'Stop';
    btnRecord.classList.add('recording');
    statusEl.textContent = 'Recording...';
    statusEl.className = 'status recording';
});

connection.on('RecordingStopped', () => {
    logMsg('info', 'Recording stopped');
    isRecording = false;
    btnRecord.textContent = 'Record';
    btnRecord.classList.remove('recording');
    statusEl.textContent = 'Ready';
    statusEl.className = 'status';
    btnPlay.disabled = false;
});

connection.on('PlaybackStarted', () => {
    isPlaying = true;
    btnPlay.textContent = 'Stop';
    statusEl.textContent = 'Playing...';
    statusEl.className = 'status playing';
});

connection.on('PlaybackStopped', () => {
    clearPlaybackHighlights();
    isPlaying = false;
    btnPlay.textContent = 'Play';
    statusEl.textContent = 'Ready';
    statusEl.className = 'status';
});

connection.on('PlaybackEvent', (evt) => {
    if (evt === 'PlaybackReachedEnd') {
        clearPlaybackHighlights();
        isPlaying = false;
        btnPlay.textContent = 'Play';
        statusEl.textContent = 'Ready';
        statusEl.className = 'status';
    }
});

connection.on('PlaybackHighlight', (lineIds) => {
    highlightLines(lineIds);
});

connection.on('ServerLog', (level, message) => {
    logMsg(level, `[server] ${message}`);
});

connection.on('AudioDevices', (devices) => {
    const select = document.getElementById('setting-mic-device');
    select.innerHTML = '<option value="">Default</option>';
    devices.forEach(d => {
        const opt = document.createElement('option');
        opt.value = d.id;
        opt.textContent = d.name;
        select.appendChild(opt);
    });
});

connection.start().then(() => {
    logMsg('info', 'SignalR connected');
    connection.invoke('GetAudioDevices');
}).catch(err => {
    logMsg('error', `SignalR connection failed: ${err}`);
    statusEl.textContent = 'Connection failed';
});

// ─── Transcript Rendering ───────────────────────────────────────────

function handleTranscriptEvent(evt) {
    // Hide import zone once we have transcript content
    importZone.classList.add('hidden');

    const lineId = evt.lineId.toString();

    if (evt.type === 'LineStarted' || evt.type === 'LineTextChanged') {
        let lineEl = editor.querySelector(`[data-line-id="${lineId}"]`);

        if (!lineEl) {
            lineEl = document.createElement('div');
            lineEl.setAttribute('data-line-id', lineId);
            lineEl.setAttribute('data-source', evt.source);

            // Speaker change detection
            if (showSpeakers && evt.hasSpeakerId && evt.speakerIndex !== lastSpeakerIndex) {
                lineEl.classList.add('speaker-change');
                const label = document.createElement('div');
                label.className = 'speaker-label';
                label.textContent = `Speaker ${evt.speakerIndex + 1}`;
                lineEl.appendChild(label);
            }
            if (evt.hasSpeakerId) {
                lineEl.setAttribute('data-speaker', evt.speakerIndex);
                lastSpeakerIndex = evt.speakerIndex;
            }

            // Source label (mic/system)
            const srcLabel = document.createElement('span');
            srcLabel.className = 'source-label ' + (evt.source === 'Microphone' ? 'mic' : 'system');
            srcLabel.textContent = evt.source === 'Microphone' ? 'mic' : 'sys';
            lineEl.appendChild(srcLabel);

            editor.appendChild(lineEl);
        }

        // Update text content (preserve labels)
        const lastTextNode = Array.from(lineEl.childNodes).find(n => n.nodeType === Node.TEXT_NODE);
        if (lastTextNode) {
            lastTextNode.textContent = evt.text;
        } else {
            lineEl.appendChild(document.createTextNode(evt.text));
        }

        // Auto-scroll to bottom
        if (autoScroll) {
            const container = document.getElementById('transcript-container');
            container.scrollTop = container.scrollHeight;
        }
    }

    if (evt.type === 'LineCompleted') {
        const lineEl = editor.querySelector(`[data-line-id="${lineId}"]`);
        if (lineEl) {
            // Update text without removing labels
            const textNode = Array.from(lineEl.childNodes).find(n => n.nodeType === Node.TEXT_NODE);
            if (textNode) {
                textNode.textContent = evt.text;
            } else {
                lineEl.appendChild(document.createTextNode(evt.text));
            }
        }
    }
}

// ─── Playback Highlighting ──────────────────────────────────────────

function highlightLines(lineIds) {
    clearPlaybackHighlights();
    lineIds.forEach(id => {
        const el = editor.querySelector(`[data-line-id="${id.toString()}"]`);
        if (el) {
            el.classList.add('playing');
            // Scroll the highlighted line into view
            el.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        }
    });
}

function clearPlaybackHighlights() {
    editor.querySelectorAll('.playing').forEach(el => el.classList.remove('playing'));
}

// ─── Controls ───────────────────────────────────────────────────────

btnRecord.addEventListener('click', () => {
    if (isRecording) {
        logMsg('info', 'Requesting stop...');
        connection.invoke('StopRecording');
    } else {
        const mic = document.getElementById('setting-mic').checked;
        const sys = document.getElementById('setting-system').checked;
        logMsg('info', `Requesting start: mic=${mic} system=${sys}`);
        connection.invoke('StartRecording', mic, sys);
    }
});

btnPlay.addEventListener('click', () => {
    if (isPlaying) {
        connection.invoke('StopPlayback');
    } else {
        connection.invoke('StartPlayback', null, null);
    }
});

// ─── Text Editing ───────────────────────────────────────────────────

editor.addEventListener('input', () => {
    // Find changed lines and send updates to server
    const lineEls = editor.querySelectorAll('[data-line-id]');
    lineEls.forEach(el => {
        const lineId = el.getAttribute('data-line-id');
        const text = el.textContent;
        connection.invoke('UpdateLineText', parseInt(lineId), text);
    });
});

// Track scroll position for auto-scroll behavior
document.getElementById('transcript-container').addEventListener('scroll', (e) => {
    const el = e.target;
    autoScroll = (el.scrollHeight - el.scrollTop - el.clientHeight) < 50;
});

// ─── File Import ─────────────────────────────────────────────────────

async function importFile(file) {
    if (!file) return;

    importZone.classList.add('hidden');
    statusEl.textContent = `Transcribing ${file.name}...`;
    statusEl.className = 'status recording';

    const formData = new FormData();
    formData.append('file', file);

    try {
        const resp = await fetch('/api/import', { method: 'POST', body: formData });
        if (resp.ok) {
            statusEl.textContent = 'Transcription complete';
            statusEl.className = 'status';
        } else {
            const err = await resp.text();
            statusEl.textContent = `Import failed: ${err}`;
            statusEl.className = 'status';
            if (!editor.hasChildNodes()) importZone.classList.remove('hidden');
        }
    } catch (err) {
        console.error('Import failed:', err);
        statusEl.textContent = 'Import failed';
        statusEl.className = 'status';
        if (!editor.hasChildNodes()) importZone.classList.remove('hidden');
    }
}

// Browse button + file input
document.getElementById('btn-browse').addEventListener('click', () => fileInput.click());
document.getElementById('btn-import').addEventListener('click', () => fileInput.click());
fileInput.addEventListener('change', () => {
    if (fileInput.files.length > 0) {
        importFile(fileInput.files[0]);
        fileInput.value = ''; // reset so same file can be re-selected
    }
});

// Also allow clicking the import zone itself
importZone.addEventListener('click', (e) => {
    if (e.target.id !== 'btn-browse') fileInput.click();
});

// Drag and drop overlay
document.addEventListener('dragenter', (e) => {
    e.preventDefault();
    dropOverlay.classList.add('visible');
});

dropOverlay.addEventListener('dragleave', (e) => {
    e.preventDefault();
    dropOverlay.classList.remove('visible');
});

dropOverlay.addEventListener('dragover', (e) => {
    e.preventDefault();
});

dropOverlay.addEventListener('drop', (e) => {
    e.preventDefault();
    dropOverlay.classList.remove('visible');
    if (e.dataTransfer.files.length > 0) {
        importFile(e.dataTransfer.files[0]);
    }
});

// ─── Document Save/Load ─────────────────────────────────────────────

document.getElementById('btn-save').addEventListener('click', async () => {
    const name = prompt('Save as:', `transcript-${new Date().toISOString().slice(0,10)}`);
    if (!name) return;
    const resp = await fetch(`/api/documents/save?name=${encodeURIComponent(name)}`, { method: 'POST' });
    if (resp.ok) {
        statusEl.textContent = `Saved: ${name}`;
        statusEl.className = 'status';
    } else {
        statusEl.textContent = 'Save failed';
    }
});

document.getElementById('btn-load').addEventListener('click', async () => {
    const listResp = await fetch('/api/documents');
    if (!listResp.ok) return;
    const docs = await listResp.json();
    if (docs.length === 0) {
        alert('No saved documents found.');
        return;
    }
    const names = docs.map((d, i) => `${i + 1}. ${d.name}`).join('\n');
    const choice = prompt(`Choose a document to load:\n${names}\n\nEnter number or name:`);
    if (!choice) return;

    let docName;
    const idx = parseInt(choice) - 1;
    if (!isNaN(idx) && idx >= 0 && idx < docs.length) {
        docName = docs[idx].name;
    } else {
        docName = choice;
    }

    const resp = await fetch(`/api/documents/load?name=${encodeURIComponent(docName)}`, { method: 'POST' });
    if (resp.ok) {
        statusEl.textContent = `Loaded: ${docName}`;
        statusEl.className = 'status';
    } else {
        statusEl.textContent = 'Load failed';
    }
});

connection.on('DocumentLoaded', (lines) => {
    editor.innerHTML = '';
    importZone.classList.add('hidden');
    lastSpeakerIndex = null;
    lines.forEach(l => {
        const lineEl = document.createElement('div');
        lineEl.setAttribute('data-line-id', l.id.toString());
        lineEl.setAttribute('data-source', l.source);

        if (showSpeakers && l.hasSpeakerId && l.speakerIndex !== lastSpeakerIndex) {
            lineEl.classList.add('speaker-change');
            const label = document.createElement('div');
            label.className = 'speaker-label';
            label.textContent = `Speaker ${l.speakerIndex + 1}`;
            lineEl.appendChild(label);
        }
        if (l.hasSpeakerId) {
            lineEl.setAttribute('data-speaker', l.speakerIndex);
            lastSpeakerIndex = l.speakerIndex;
        }

        const srcLabel = document.createElement('span');
        srcLabel.className = 'source-label ' + (l.source === 'Microphone' ? 'mic' : 'system');
        srcLabel.textContent = l.source === 'Microphone' ? 'mic' : 'sys';
        lineEl.appendChild(srcLabel);
        lineEl.appendChild(document.createTextNode(l.text));
        editor.appendChild(lineEl);
    });
    btnPlay.disabled = false;
});

// ─── Export ──────────────────────────────────────────────────────────

document.getElementById('btn-export-srt').addEventListener('click', async () => {
    const resp = await fetch('/api/export/srt', { method: 'POST' });
    if (!resp.ok) return;
    const text = await resp.text();
    downloadFile('transcript.srt', text, 'text/plain');
});

document.getElementById('btn-export-wav').addEventListener('click', async () => {
    const resp = await fetch('/api/export/wav', { method: 'POST' });
    if (!resp.ok) return;
    const blob = await resp.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'recording.wav';
    a.click();
    URL.revokeObjectURL(url);
});

function downloadFile(name, content, type) {
    const blob = new Blob([content], { type });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = name;
    a.click();
    URL.revokeObjectURL(url);
}

// ─── Side Panels (push content, not overlay) ───────────────────────

function togglePanel(panelId) {
    const panel = document.getElementById(panelId);
    const isOpen = panel.classList.contains('open');
    // Close all panels first
    document.querySelectorAll('.side-panel.open').forEach(p => p.classList.remove('open'));
    // Toggle the requested one (if it was closed, open it)
    if (!isOpen) panel.classList.add('open');
}

document.getElementById('btn-settings').addEventListener('click', () => togglePanel('settings-panel'));
document.getElementById('btn-close-settings').addEventListener('click', () => {
    document.getElementById('settings-panel').classList.remove('open');
});

document.getElementById('btn-logs').addEventListener('click', () => togglePanel('logs-panel'));
document.getElementById('btn-close-logs').addEventListener('click', () => {
    document.getElementById('logs-panel').classList.remove('open');
});
document.getElementById('btn-clear-logs').addEventListener('click', () => {
    document.getElementById('log-output').innerHTML = '';
});

// ─── Debug Logging ──────────────────────────────────────────────────

function logMsg(level, msg) {
    const el = document.getElementById('log-output');
    const entry = document.createElement('div');
    entry.className = 'log-entry log-' + level;
    const now = new Date();
    const ts = now.toLocaleTimeString('en-GB', { hour12: false }) + '.' + String(now.getMilliseconds()).padStart(3, '0');
    entry.innerHTML = `<span class="log-time">${ts}</span>${escapeHtml(msg)}`;
    el.appendChild(entry);
    // Keep scrolled to bottom
    el.scrollTop = el.scrollHeight;
    // Cap at 500 entries
    while (el.children.length > 500) el.removeChild(el.firstChild);
}

function escapeHtml(s) {
    return s.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');
}

document.getElementById('setting-fontsize').addEventListener('input', (e) => {
    editor.style.fontSize = e.target.value + 'px';
    saveSettings();
});

document.getElementById('setting-speakers').addEventListener('change', (e) => {
    showSpeakers = e.target.checked;
    saveSettings();
});

document.getElementById('setting-source').addEventListener('change', (e) => {
    showSource = e.target.checked;
    if (showSource) {
        editor.classList.add('show-source');
    } else {
        editor.classList.remove('show-source');
    }
    saveSettings();
});

// Save capture settings on change too
document.getElementById('setting-mic').addEventListener('change', saveSettings);
document.getElementById('setting-system').addEventListener('change', saveSettings);
document.getElementById('setting-echo').addEventListener('change', saveSettings);

// ─── Model Selection ────────────────────────────────────────────────

let modelListData = null;

async function loadModelList() {
    const select = document.getElementById('setting-model');
    const info = document.getElementById('model-info');
    const dlBtn = document.getElementById('btn-download-model');
    try {
        const resp = await fetch('/api/models');
        if (!resp.ok) {
            select.innerHTML = '<option value="">Failed to load</option>';
            return;
        }
        const data = await resp.json();
        modelListData = data;
        select.innerHTML = '';

        data.models.forEach(m => {
            const opt = document.createElement('option');
            opt.value = m.name;
            opt.textContent = m.isDownloaded
                ? m.displayName
                : `${m.displayName} (not downloaded)`;
            if (m.name === data.activeModel) opt.selected = true;
            select.appendChild(opt);
        });

        const active = data.models.find(m => m.name === data.activeModel);
        if (active) info.textContent = active.description;
        updateDownloadButton();
    } catch (e) {
        console.error('Failed to load models:', e);
        select.innerHTML = '<option value="">Failed to load</option>';
    }
}

function updateDownloadButton() {
    const select = document.getElementById('setting-model');
    const dlBtn = document.getElementById('btn-download-model');
    if (!modelListData) return;
    const selected = modelListData.models.find(m => m.name === select.value);
    if (selected && !selected.isDownloaded) {
        dlBtn.hidden = false;
        dlBtn.textContent = 'Download';
        dlBtn.disabled = false;
    } else {
        dlBtn.hidden = true;
    }
}

document.getElementById('setting-model').addEventListener('change', async (e) => {
    const modelName = e.target.value;
    if (!modelName) return;
    const info = document.getElementById('model-info');
    updateDownloadButton();

    const selected = modelListData?.models.find(m => m.name === modelName);
    if (selected && !selected.isDownloaded) {
        info.textContent = `${selected.description} — click Download to get this model`;
        return;
    }

    info.textContent = 'Switching...';
    try {
        const resp = await fetch(`/api/models/switch/${encodeURIComponent(modelName)}`, { method: 'POST' });
        if (resp.ok) {
            info.textContent = 'Model will be used for the next recording.';
            setTimeout(loadModelList, 1000);
        } else {
            const err = await resp.text();
            info.textContent = `Switch failed: ${err}`;
        }
    } catch (err) {
        info.textContent = 'Switch failed';
    }
});

document.getElementById('btn-download-model').addEventListener('click', async () => {
    const select = document.getElementById('setting-model');
    const info = document.getElementById('model-info');
    const dlBtn = document.getElementById('btn-download-model');
    const modelName = select.value;
    if (!modelName) return;

    dlBtn.disabled = true;
    dlBtn.textContent = 'Downloading...';
    info.textContent = 'Downloading model — this may take a few minutes...';

    try {
        const resp = await fetch(`/api/models/download/${encodeURIComponent(modelName)}`, { method: 'POST' });
        if (resp.ok) {
            info.textContent = 'Download complete! Switching to model...';
            dlBtn.hidden = true;
            // Auto-switch to the newly downloaded model
            await fetch(`/api/models/switch/${encodeURIComponent(modelName)}`, { method: 'POST' });
            setTimeout(loadModelList, 500);
        } else {
            const err = await resp.text();
            info.textContent = `Download failed: ${err}`;
            dlBtn.textContent = 'Retry';
            dlBtn.disabled = false;
        }
    } catch (err) {
        info.textContent = 'Download failed — check your internet connection';
        dlBtn.textContent = 'Retry';
        dlBtn.disabled = false;
    }
});

// Load model list and system info on startup
loadModelList();

async function loadAboutInfo() {
    const el = document.getElementById('about-info');
    try {
        const resp = await fetch('/api/info');
        if (!resp.ok) { el.textContent = 'Could not load info'; return; }
        const data = await resp.json();

        const libVer = data.nativeLibrary.loadedVersion
            ? `v${Math.floor(data.nativeLibrary.loadedVersion / 10000)}.${Math.floor((data.nativeLibrary.loadedVersion % 10000) / 100)}.${data.nativeLibrary.loadedVersion % 100}`
            : 'not loaded';

        el.innerHTML = `
            <div class="about-row"><span class="about-label">Runtime</span><span>${data.runtime}</span></div>
            <div class="about-row"><span class="about-label">OS</span><span>${data.os}</span></div>
            <div class="about-row"><span class="about-label">Engine</span><span><a href="https://github.com/moonshine-ai/moonshine" target="_blank">moonshine-voice</a> (${libVer})</span></div>
            <div class="about-row"><span class="about-label">Inference</span><span>${data.inference}</span></div>
            <div class="about-row"><span class="about-label">Tokenizer</span><span>${data.tokenizer}</span></div>
            <div class="about-row"><span class="about-label">Audio</span><span>${data.audioCapture}</span></div>
            <div class="about-row"><span class="about-label">Source</span><span><a href="https://github.com/jonx/MoonshineNoteTakerCharp" target="_blank">github.com/jonx</a></span></div>
        `;
    } catch (e) {
        el.textContent = 'Could not load info';
    }
}
loadAboutInfo();
