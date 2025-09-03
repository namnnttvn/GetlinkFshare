// script.js
$(document).ready(function () {
    const API_BASE_URL = ""; // để rỗng nếu cùng origin
    const TOKEN_KEY = "fshareApiToken";
    let signalRConnection = null;
    
    // Lưu map dữ liệu storage theo accountId
    const storageMapByAccount = new Map();

    function stripLabelPrefix(s) {
        if (!s) return "-";
        // bỏ các prefix như "Sử dụng: ", "Còn khả dụng: "
        return s.replace(/^Sử dụng:\s*/i, "").replace(/^Còn khả dụng:\s*/i, "");
    }

    function formatTime(dtStr) {
        if (!dtStr) return "-";
        const d = new Date(dtStr);
        if (isNaN(d.getTime())) return "-";
        return d.toLocaleString("vi-VN");
    }

    function updateStorageInfoForSelected() {
        const $sel = $("#accountSelect");
        let id = parseInt($sel.val(), 10);
        if (!id || !storageMapByAccount.has(id)) {
            // nếu chưa có gì, chọn id nhỏ nhất hiện có
            const first = [...storageMapByAccount.keys()].sort((a, b) => a - b)[0];
            if (first) { id = first; $sel.val(first); }
        }
        const info = storageMapByAccount.get(id);
        if (!info) {
            $("#storage-used").text("-");
            $("#storage-available").text("-");
            $("#storage-updated").text("-");
            return;
        }
        $("#storage-used").text(stripLabelPrefix(info.usedStorage));
        $("#storage-available").text(stripLabelPrefix(info.availableToday));
        $("#storage-updated").text(formatTime(info.lastUpdated));
    }

    function populateAccountSelect() {
        const $sel = $("#accountSelect");
        const current = $sel.val();
        $sel.empty();

        const ids = [...storageMapByAccount.keys()].sort((a, b) => a - b);
        if (ids.length === 0) {
            $sel.append(`<option value="1">Account #1</option>`);
            return;
        }
        ids.forEach(id => $sel.append(`<option value="${id}">Account #${id}</option>`));

        // Nếu current còn hợp lệ thì giữ nguyên, không thì chọn cái đầu
        if (current && storageMapByAccount.has(parseInt(current, 10))) {
            $sel.val(current);
        } else {
            $sel.val(ids[0]);
        }
    }

    // Chuẩn hoá tuple từ server (Item1/Item2 | item1/item2 | AccountId/Info | accountId/info)
    function normalizeTuple(obj) {
        if (!obj) return null;
        const accountId = obj.accountId ?? obj.AccountId ?? obj.item1 ?? obj.Item1 ?? obj.Item ?? obj[0];
        const info = obj.info ?? obj.Info ?? obj.item2 ?? obj.Item2 ?? obj[1];
        const idNum = typeof accountId === "string" ? parseInt(accountId, 10) : accountId;
        if (!idNum || !info) return null;
        return { accountId: idNum, info };
    }

    function checkLoginState() {
        const tok = localStorage.getItem(TOKEN_KEY);
        if (tok) {
            $("#login-section").hide(); $("#scraping-section").show();
            if (!signalRConnection) startSignalRConnection(tok);
            
        } else {
            $("#login-section").show(); $("#scraping-section").hide();
        }
    }

    function startSignalRConnection(jwtToken) {
        signalRConnection = new signalR.HubConnectionBuilder()
            .withUrl("/fshareInfoHub", { accessTokenFactory: () => jwtToken })
            .withAutomaticReconnect()
            .build();

        // Nhận dữ liệu storage từ server
        signalRConnection.on("ReceiveStorageInfo", function (payload) {
            // payload có thể là: mảng tuple [(accountId, info), ...] hoặc 1 object StorageInfo đơn
            storageMapByAccount.clear();
            console.log(payload);
            if (Array.isArray(payload)) {
                payload.forEach(x => {
                    const t = normalizeTuple(x);
                    if (t) storageMapByAccount.set(t.accountId, t.info);
                });
            } else if (payload && typeof payload === "object") {
                // fallback kiểu cũ: chỉ 1 StorageInfo -> gán cho account 1
                storageMapByAccount.set(1, payload);
            }

            populateAccountSelect();
            updateStorageInfoForSelected();
        });

        signalRConnection.start().catch(console.error);
    }

    // ----- LOGIN -----
    $("#login-form").on("submit", function (e) {
        e.preventDefault();
        const username = $("#username").val();
        const password = $("#password").val();
        $("#login-message").html('<span class="text-blue-500">Đang đăng nhập...</span>');

        $.ajax({
            url: `${API_BASE_URL}/api/auth/login`,
            method: "POST",
            contentType: "application/json",
            data: JSON.stringify({ username, password }),
            success: res => { localStorage.setItem(TOKEN_KEY, res.token); checkLoginState(); },
            error: jq => $("#login-message").html(`<span class="text-red-500">Lỗi: ${jq.responseText || "Không xác định"}</span>`)
        });
    });

    // Khi đổi account -> cập nhật ô dung lượng hiển thị
    $("#accountSelect").on("change", updateStorageInfoForSelected);

    // ----- PREPARE DOWNLOAD -----
    $("#scraping-form").on("submit", function (e) {
        e.preventDefault();
        const fshareUrl = $("#fshareUrl").val();
        const filePassword = $("#filePassword").val();
        const accountId = parseInt($("#accountSelect").val(), 10) || 1;

        const $result = $("#scraping-result");
        const $btn = $(this).find('button[type="submit"]');

        const jwt = localStorage.getItem(TOKEN_KEY);
        if (!jwt) { alert("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại."); if (signalRConnection) { signalRConnection.stop(); signalRConnection = null; } checkLoginState(); return; }
        if (!fshareUrl) { alert("Vui lòng nhập URL Fshare."); return; }

        const data = { fshareUrl, accountId };
        if (filePassword) data.filePassword = filePassword;

        $btn.prop("disabled", true);
        $btn.find(".button-text").text("Đang xử lý...");
        $btn.find(".loader").removeClass("hidden");
        $result.addClass("hidden").html("");

        $.ajax({
            url: `${API_BASE_URL}/api/scraping/prepare-download`,
            method: "GET",
            data,
            beforeSend: xhr => xhr.setRequestHeader("Authorization", `Bearer ${jwt}`),
            success: (res) => {
                const { proxyUrl, fileName } = res;

                const html = `
          <h3 class="font-bold mb-2 text-gray-800">Link tải đã sẵn sàng!</h3>
          <div class="text-sm text-gray-600">
            <p><strong>Tên file:</strong> ${fileName || "Không rõ"}</p>
          </div>
          <div class="mt-4">
            <a id="download-now"
               href="${proxyUrl}"
               class="inline-block w-full text-center bg-green-600 hover:bg-green-700 text-white font-bold py-2 px-4 rounded">
               Tải xuống ngay
            </a>
          </div>
          <p class="text-xs text-gray-500 mt-2">Lưu ý: Link tải chỉ có hiệu lực trong 10 phút.</p>`;
                $result.html(html).removeClass("hidden").removeClass("border-red-300").addClass("border-gray-200");
            },
            error: (jq) => {
                if (jq.status === 401) {
                    alert("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
                    localStorage.removeItem(TOKEN_KEY);
                    if (signalRConnection) { signalRConnection.stop(); signalRConnection = null; }
                    checkLoginState();
                } else {
                    const msg = jq.responseText || "Lỗi không xác định.";
                    $result.html(`
            <h3 class="font-bold mb-2 text-red-700">Đã xảy ra lỗi</h3>
            <pre class="text-red-800 whitespace-pre-wrap break-all">${msg}</pre>
          `).removeClass("hidden").removeClass("border-gray-200").addClass("border-red-300");
                }
            },
            complete: () => {
                $btn.prop("disabled", false);
                $btn.find(".button-text").text("Chuẩn bị Link Tải");
                $btn.find(".loader").addClass("hidden");
            }
        });
    });

    // ----- ONE BUTTON DOWNLOAD (có kiểm tra lỗi trước) -----
    $("#scraping-result").on("click", "#download-now", async function (e) {
        e.preventDefault();
        const url = $(this).attr("href");
        const $a = $(this);
        const $result = $("#scraping-result");

        $a.prop("disabled", true).addClass("opacity-60 cursor-not-allowed");

        try {
            const res = await fetch(url, {
                method: "GET",
                headers: { "Range": "bytes=0-0" },
                cache: "no-store",
            });

            if (res.status === 200 || res.status === 206) {
                window.location.href = url;
                return;
            }

            let msg = "Đã xảy ra lỗi.";
            try { msg = await res.text(); } catch { }
            $result.html(`
        <h3 class="font-bold mb-2 text-red-700">Không thể tải</h3>
        <div class="text-sm text-red-800">
          <p><strong>Mã lỗi:</strong> ${res.status}</p>
          <pre class="whitespace-pre-wrap break-all mt-1">${msg || "Không rõ nguyên nhân"}</pre>
        </div>`).removeClass("hidden").removeClass("border-gray-200").addClass("border-red-300");
        } catch (err) {
            $result.html(`
        <h3 class="font-bold mb-2 text-red-700">Không thể tải</h3>
        <div class="text-sm text-red-800">
          <pre class="whitespace-pre-wrap break-all">${(err && err.message) || err || "Lỗi không xác định"}</pre>
        </div>`).removeClass("hidden").removeClass("border-gray-200").addClass("border-red-300");
        } finally {
            $a.prop("disabled", false).removeClass("opacity-60 cursor-not-allowed");
        }
    });

    // ----- LOGOUT -----
    $("#logout-button").on("click", function () {
        localStorage.removeItem(TOKEN_KEY);
        if (signalRConnection) { signalRConnection.stop(); signalRConnection = null; }
        $("#scraping-result").addClass("hidden").html("");
        $("#fshareUrl").val("");
        $("#filePassword").val("");
        $("#login-message").html("");
        $("#login-section").show(); $("#scraping-section").hide();
    });

    checkLoginState();
});
