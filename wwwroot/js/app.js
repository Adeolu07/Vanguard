// Behaviour is attached through data-* attributes, so pages carry no inline script.
(() => {
    const $ = (selector, root = document) => root.querySelector(selector);
    const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];
    const naira = value => '₦' + Number(value || 0).toLocaleString('en-NG', { minimumFractionDigits: 2, maximumFractionDigits: 2 });

    async function api(url, body) {
        const response = await fetch(url, {
            method: body === undefined ? 'GET' : 'POST',
            headers: {
                Accept: 'application/json',
                'Content-Type': 'application/json',
                RequestVerificationToken: $('meta[name="csrf-token"]')?.content ?? ''
            },
            body: body === undefined ? undefined : JSON.stringify(body)
        });
        const json = await response.json().catch(() => ({}));
        return { ok: response.ok && json.success !== false, data: json.data ?? json, error: json.error ?? json.message };
    }

    function say(element, message, ok = false) {
        element.textContent = message;
        element.className = message ? `flash ${ok ? 'flash-ok' : 'flash-error'}` : '';
    }

    async function busy(button, work) {
        button.disabled = true;
        try { return await work(); }
        catch { return { ok: false, error: 'Network error. Check your connection and try again.' }; }
        finally { button.disabled = false; }
    }

    // Dialogs
    $$('[data-open]').forEach(b => b.addEventListener('click', () => $(b.dataset.open).showModal()));
    $$('[data-close]').forEach(b => b.addEventListener('click', () => b.closest('dialog').close()));
    $$('dialog').forEach(d => d.addEventListener('click', e => { if (e.target === d) d.close(); }));
    $$('[data-print]').forEach(b => b.addEventListener('click', () => print()));

    // One click, one submission: a double tap must not book or pay twice.
    document.addEventListener('submit', e => {
        const form = e.target;
        setTimeout(() => {
            if (!e.defaultPrevented) $$('button[type=submit]', form).forEach(b => { b.disabled = true; });
        });
    });
    addEventListener('pageshow', e => { if (e.persisted) $$('button[type=submit]').forEach(b => { b.disabled = false; }); });

    // Balance
    const balance = $('[data-balance]');
    if (balance) {
        let shown = true, text = balance.textContent;
        const paint = () => { balance.textContent = shown ? text : '••••••'; };
        if (balance.dataset.balance === 'live') {
            api('/api/wallet/balance', {})
                .then(r => { text = r.ok ? naira(r.data.balance) : 'Unavailable'; })
                .catch(() => { text = 'Unavailable'; })
                .finally(paint);
        }
        $('[data-balance-toggle]')?.addEventListener('click', e => {
            shown = !shown;
            e.currentTarget.textContent = shown ? 'Hide balance' : 'Show balance';
            paint();
        });
    }

    // Fare total
    const seats = $('[data-fare]');
    if (seats) {
        const update = () => {
            const count = seats.dataset.flat === 'true' ? 1 : Number(seats.value) || 0;
            $('#fareTotal').textContent = naira(Number(seats.dataset.fare) * count);
        };
        seats.addEventListener('input', update);
        update();
    }

    // Transaction receipt
    const receipt = $('#receipt');
    $$('.txn').forEach(row => row.addEventListener('click', () => {
        $$('[data-slot]', receipt).forEach(slot => { slot.textContent = row.dataset[slot.dataset.slot] || '—'; });
        receipt.showModal();
    }));

    // Fund wallet
    const fund = $('#fundButton');
    fund?.addEventListener('click', async () => {
        const status = $('#fundStatus');
        say(status, '');
        const result = await busy(fund, () => api('/api/wallet/nameenquiry', { customerId: '' }));
        if (!result.ok) return say(status, result.error || 'Unable to load account details.');
        $('#fundNumber').textContent = result.data.accountNumber || '—';
        $('#fundBank').textContent = result.data.bankName || '—';
        $('#fundName').textContent = result.data.accountName || '—';
        $('#fundDialog').showModal();
    });
    $('#copyAccount')?.addEventListener('click', async e => {
        const button = e.currentTarget;
        try {
            await navigator.clipboard.writeText($('#fundNumber').textContent);
            button.textContent = 'Copied';
        } catch { button.textContent = 'Copy failed'; }
        setTimeout(() => { button.textContent = 'Copy account number'; }, 1500);
    });

    // Marshal cash out
    const cashout = $('#cashoutButton');
    cashout?.addEventListener('click', async () => {
        const status = $('#cashoutStatus');
        say(status, '');
        const result = await busy(cashout, () => api('/marshal/wallet/bankaccount'));
        if (!result.ok) return say(status, result.error || 'Could not load your bank account.');
        $('#payoutName').textContent = result.data.accountName;
        $('#payoutAccount').textContent = `${result.data.accountNumber}, ${result.data.bankName}`;
        say($('#cashoutMessage'), '');
        $('#cashoutDialog').showModal();
    });
    $('#cashoutForm')?.addEventListener('submit', async e => {
        e.preventDefault();
        const message = $('#cashoutMessage');
        const button = $('button[type=submit]', e.target);
        const result = await busy(button, () => api('/marshal/wallet/cashout', { amount: Number($('#cashoutAmount').value) }));
        say(message, result.ok ? 'Cash out sent.' : result.error || 'Cash out failed.', result.ok);
        if (result.ok) {
            button.disabled = true;
            setTimeout(() => location.reload(), 1500);
        }
    });

    // Payout account check (the server verifies again on save)
    const bankForm = $('#bankForm');
    if (bankForm) {
        const verify = $('#verifyBank'), save = $('#saveBank'), status = $('#bankStatus');
        const reset = () => { save.disabled = true; say(status, ''); };
        bankForm.addEventListener('input', reset);
        bankForm.addEventListener('submit', e => { if (save.disabled) { e.preventDefault(); verify.click(); } });
        verify.addEventListener('click', async () => {
            if (!bankForm.reportValidity()) return;
            const { accountNumber, bankCode } = bankForm.elements;
            const result = await busy(verify, () => api('/api/cip/nameenquiry', { accountNumber: accountNumber.value, bankCode: bankCode.value }));
            say(status, result.ok ? `Account found: ${result.data.accountName}` : result.error || 'Could not verify that account.', result.ok);
            save.disabled = !result.ok;
        });
    }

    // Camera scanning, where the browser can read QR codes natively
    const camera = $('#cameraButton');
    if (camera && 'BarcodeDetector' in window && navigator.mediaDevices) {
        camera.hidden = false;
        camera.addEventListener('click', async () => {
            const video = $('#cameraView'), status = $('#cameraStatus');
            let stream;
            try {
                const detector = new BarcodeDetector({ formats: ['qr_code'] });
                stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' } });
                video.srcObject = stream;
                video.hidden = false;
                camera.disabled = true;
                await video.play();
                const timer = setInterval(async () => {
                    const [code] = await detector.detect(video).catch(() => []);
                    if (!code) return;
                    clearInterval(timer);
                    stream.getTracks().forEach(t => t.stop());
                    $('#ticketCode').value = code.rawValue;
                    $('#scanForm').requestSubmit();
                }, 300);
            } catch {
                stream?.getTracks().forEach(t => t.stop());
                video.hidden = true;
                camera.disabled = false;
                say(status, 'The camera could not be opened. Paste the ticket code instead.');
            }
        });
    }
})();
