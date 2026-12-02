async (command, input) => {
    const orders = "/yw/mould/workOrderOutNew";
    const findPage = path => {
        if (location.pathname === path) return window;
        for (const frame of document.querySelectorAll("iframe")) {
            try {
                if (frame.getClientRects().length && frame.contentWindow?.location.pathname === path) {
                    return frame.contentWindow;
                }
            } catch {
                // Ignore unrelated cross-origin frames.
            }
        }
        throw new Error("当前页面与操作不匹配，请先打开对应表单。");
    };
    const normalizeLines = value => String(value ?? "").replace(/\r\n?/g, "\n");
    const read = (doc, selector) => doc.querySelector(selector)?.value ?? "";
    const visible = control => control && !control.disabled && control.getClientRects().length > 0;
    const batchConfirmation = Symbol.for("provincial-consultation.batch-confirmation");

    async function table(path, fields) {
        const response = await fetch(path, {
            method: "POST",
            credentials: "same-origin",
            headers: { "X-Requested-With": "XMLHttpRequest" },
            body: new URLSearchParams(fields)
        });
        if (!response.ok || !response.headers.get("content-type")?.toLowerCase().includes("json")) {
            throw new Error("账号登录已失效，或平台未返回有效清单。");
        }
        const result = await response.json();
        if (String(result.code) !== "0" || !Array.isArray(result.rows)) {
            throw new Error("平台未返回可识别的清单。");
        }
        return result;
    }

    async function accountDirectory(name) {
        return table("/yw/system/user/selectUserListOfProStep", {
            pageSize: "50", pageNum: "1", status: "0", delFlag: "0", userName: name
        });
    }

    if (command === "findRecipients") {
        const name = input.name.trim();
        if (!name) throw new Error("请先输入平台人员姓名。");
        const result = await accountDirectory(name);
        const people = result.rows.filter(row =>
            /^[0-9]+$/.test(String(row.userId)) && String(row.userId) !== input.senderId &&
            String(row.userName ?? "").trim().includes(name) && String(row.loginName ?? "").trim());
        return {
            complete: result.total != null && Number(result.total) === result.rows.length,
            people: people.map(row => ({
                id: String(row.userId), name: String(row.userName).trim(), login: String(row.loginName).trim()
            }))
        };
    }

    const matchesDraft = (row, draft) =>
        row.runWay === draft.application.code &&
        row.module === draft.module.code &&
        String(row.item ?? "") === (draft.item?.code ?? "") &&
        String(row.problemType ?? "") === draft.problemType.code &&
        row.title === draft.title && normalizeLines(row.description) === normalizeLines(draft.description);

    if (command === "readIdentity") {
        if (location.pathname === "/yw/login" || document.querySelector("#signupForm")) {
            return { identity: null };
        }
        const response = await fetch("/yw/system/user/profile", { credentials: "same-origin", cache: "no-store" });
        if (response.status === 401 || new URL(response.url).pathname === "/yw/login") {
            return { identity: null };
        }
        if (!response.ok || new URL(response.url).pathname !== "/yw/system/user/profile") {
            throw new Error("平台未能返回个人中心，请稍后核对登录。");
        }
        const doc = new DOMParser().parseFromString(await response.text(), "text/html");
        if (doc.querySelector("#signupForm")) return { identity: null };
        const id = read(doc, "#userId");
        const name = read(doc, "#userName").trim();
        if (!/^[0-9]+$/.test(id) || !name) {
            throw new Error("无法核验这个会话的账号身份。");
        }
        const matches = (await accountDirectory(name)).rows.filter(row => String(row.userId) === id);
        const login = matches.length === 1 ? String(matches[0].loginName ?? "") : "";
        if (!login) throw new Error("个人中心身份与账号目录无法对上，请重新登录。");
        return { identity: { id, name, login } };
    }

    if (command === "findCreated") {
        const result = await table(orders + "/list", { pageSize: "50", pageNum: "1", status: "", title: input.draft.title });
        if (!Number.isInteger(Number(result.total)) || Number(result.total) > result.rows.length) {
            throw new Error("同标题的查询结果未全部返回，暂时无法自动核对编号。");
        }
        const matches = result.rows.filter(row =>
            String(row.liaison) === input.senderId && matchesDraft(row, input.draft) &&
            /^[0-9]{13}$/.test(String(row.workOrderCode)));
        const numbers = rows => [...new Set(rows.map(row => String(row.workOrderCode)))];
        return {
            numbers: numbers(matches),
            assignedNumbers: numbers(matches.filter(row => input.handlerId &&
                String(row.currentAgent) === input.handlerId && String(row.status) === "27"))
        };
    }

    if (command === "runBatchConfirmation") {
        const path = orders + (input.handlingId ? "/toInvite/" + input.handlingId : "/add");
        const page = findPage(path);
        const pending = page[batchConfirmation];
        if (!pending || pending.key !== input.key) {
            throw new Error("当前页面没有匹配的批次确认，请核对该行进度。");
        }
        delete page[batchConfirmation];
        if (!pending.run()) throw new Error("平台表单与本批次工单不一致，当前行未提交。");
        return { key: input.key };
    }

    if (command === "openCreateConfirmation" || command === "openHandleConfirmation") {
        const creating = command === "openCreateConfirmation";
        const page = findPage(orders + (creating ? "/add" : "/toInvite/" + input.handlingId));
        if (!creating && (page.workOrder?.id !== input.handlingId ||
            read(page.document, "#workOrderCode") !== input.number)) {
            throw new Error("办理表单的编号已变化，请重新打开这条待办。");
        }
        const button = page.document.querySelector(creating ? '[onclick="submitHandler(27)"]' : "#submitHandlerButton");
        const expected = creating ? "submitHandler(27)" : "submitHandler()";
        const $ = page.jQuery;
        if (!visible(button) || button.getAttribute("onclick") !== expected ||
            typeof $?.modal?.confirm !== "function" || typeof $.ajax !== "function") {
            throw new Error("当前平台表单的确认按钮无法识别。");
        }

        const exactFields = creating ? {
            processType: "27", liaison: input.senderId, currentAgent: input.handlerId,
            workOrderCode: "", runWay: input.draft.application.code, module: input.draft.module.code,
            item: input.draft.item?.code ?? "", problemType: input.draft.problemType.code,
            title: input.draft.title, description: input.draft.description,
            inviteRemark: "", inviteOpers: ""
        } : {
            processType: "12", processType2: "5", workOrderCode: input.number,
            inviteRemark: input.draft.remark, inviteOpers: ""
        };
        const confirm = $.modal.confirm;
        delete page[batchConfirmation];
        await new Promise((resolve, reject) => {
            const finish = () => {
                clearTimeout(timer);
                if ($.modal.confirm === intercept) $.modal.confirm = confirm;
            };
            const timer = setTimeout(() => {
                finish();
                reject(new Error("平台未打开工单确认框，请查看左侧提示。"));
            }, 10000);
            function intercept(message, submit) {
                if (message !== "是否确认提交工单？" || typeof submit !== "function") {
                    return confirm.apply(this, arguments);
                }
                finish();
                try {
                    function guardedSubmit(...args) {
                        const ajax = $.ajax;
                        let dispatched = false;
                        $.ajax = function (options) {
                            const body = options?.data;
                            const matches = typeof body?.getAll === "function" &&
                                Object.entries(exactFields).every(([key, value]) => {
                                    const actual = body.getAll(key);
                                    return actual.length === 1 && normalizeLines(actual[0]) === normalizeLines(value);
                                }) && !body.has("file") && !body.has("file1");
                            const destination = new URL(String(options?.url), page.location.href);
                            if (destination.origin !== page.location.origin || destination.pathname !== orders + "/submitWorkOrderAndInvite" ||
                                options?.type !== "POST" || !matches || dispatched) {
                                if (!input.batch) $.modal.alertWarning("提交字段与当前清单工单不一致。请在工具中重新打开该条工单。");
                                return;
                            }
                            dispatched = true;
                            return ajax.call(this, {
                                ...options, headers: { ...options.headers, "X-Provincial-Confirmation": input.key }
                            });
                        };
                        try {
                            submit.apply(this, args);
                            return dispatched;
                        } finally {
                            $.ajax = ajax;
                        }
                    }
                    if (input.batch) {
                        page[batchConfirmation] = { key: input.key, run: guardedSubmit };
                    } else {
                        confirm.call(this, message, guardedSubmit);
                    }
                    resolve();
                } catch (error) {
                    reject(error);
                }
            }
            $.modal.confirm = intercept;
            try {
                button.click();
            } catch (error) {
                finish();
                reject(error);
            }
        });
        return { key: input.key };
    }

    if (command === "prepareNew" || command === "verifyNew") {
        const filling = command === "prepareNew";
        const draft = input.draft ?? input;
        const page = findPage(orders + "/add");
        const doc = page.document;
        const form = doc.getElementById("form-workOrder-add");
        if (!form || read(doc, "#workOrderCode")) {
            throw new Error("请打开空白新增工单页后再预填。");
        }

        function select(id, code, label) {
            const control = doc.getElementById(id);
            const option = [...(control?.options ?? [])]
                .find(candidate => candidate.value === code && (!label || candidate.text.trim() === label));
            if (!visible(control) || !option || option.disabled) {
                throw new Error("在线下拉选项与模板不一致，请核对当前表单和平台字典。");
            }
            if (filling && control.value !== code) {
                control.value = code;
                control.dispatchEvent(new page.Event("change", { bubbles: true }));
            }
            if (control.value !== code) {
                throw new Error("左侧表单已修改，请从工具重新打开这条工单。");
            }
        }

        select("applyType", draft.application.code, draft.application.label);
        select("module", draft.module.code, draft.module.label);
        select("item", draft.item?.code ?? "", draft.item?.label);
        select("problemType", draft.problemType.code, draft.problemType.label);

        const title = doc.getElementById("title");
        const description = doc.getElementById("description");
        if (!visible(title) || !visible(description)) {
            throw new Error("标题或描述控件不可用，请核对当前页。");
        }
        if (filling) {
            title.value = draft.title;
            description.value = draft.description;
        }
        if (title.value !== draft.title || description.value !== normalizeLines(draft.description)) {
            throw new Error("页面回读与 Excel 不一致，请核对标题或描述。");
        }

        if (input.senderId && read(doc, 'input[name="userId"]') !== input.senderId) {
            throw new Error("新增表单的发起身份与选定账号不一致。");
        }
        if (input.handler) {
            const matches = (await accountDirectory(input.handler.name)).rows
                .filter(row => String(row.userId) === input.handler.id &&
                    String(row.loginName ?? "").trim().toLowerCase() === input.handler.login.toLowerCase());
            const target = doc.getElementById("currentAgent");
            const targetName = doc.getElementById("currentAgentName");
            if (matches.length !== 1 || !target || !visible(targetName) || page.isProvince !== true) {
                throw new Error("发起账号无法在平台转办目录中选中这位处理账号。");
            }
            if (filling) {
                target.value = input.handler.id;
                targetName.value = input.handler.name;
            }
            if (target.value !== input.handler.id || targetName.value !== input.handler.name) {
                throw new Error("网页的转办对象已变化，请重新选择当前工单。");
            }
        }

        const recipientId = read(doc, "#currentAgent");
        return {
            recipient: read(doc, "#currentAgentName"),
            hasSingleRecipient: recipientId.split(",").filter(Boolean).length === 1,
            canTransferDirectly: page.isProvince === true,
            hasInitiator: Boolean(read(doc, 'input[name="userId"]')),
            hasCity: Boolean(read(doc, "#city")),
            mayRequireBusinessConfirmation: draft.mayRequireBusinessConfirmation
        };
    }

    if (command === "findPending") {
        if (!/^[0-9]{13}$/.test(input.number)) throw new Error("工单编号格式不正确。");
        if (location.pathname === "/yw/login" || document.querySelector('input[name="validateCode"]')) {
            throw new Error("请先用有待办办理权限的账号登录。");
        }

        const result = await table(orders + "/list", {
            pageSize: "10", pageNum: "1", workOrderCode: input.number, status: "-1"
        });
        const matches = result.rows.filter(row =>
            String(row.workOrderCode) === input.number && String(row.status) === "27" && row.runWay === "jy" &&
            (!input.handlerId || String(row.currentAgent) === input.handlerId) &&
            (!input.senderId || String(row.liaison) === input.senderId) &&
            (!input.draft || matchesDraft(row, input.draft)));
        if (matches.length !== 1) {
            throw new Error("当前处理账号没有匹配的待办。请核对转办对象、工单编号和状态。");
        }
        const handlingId = matches[0].id;
        if (typeof handlingId !== "string" || !/^[0-9]{32}$/.test(handlingId)) {
            throw new Error("平台待办缺少有效办理标识，请核对工单后重试。");
        }
        return { number: input.number, handlingId };
    }

    if (command === "prepareHandling") {
        const page = findPage(orders + "/toInvite/" + input.handlingId);
        const doc = page.document;
        const pending = page.workOrder;
        if (!pending) {
            const text = (doc.querySelector("pre")?.textContent || doc.body?.innerText || "").trim();
            let rejection;
            if (text.startsWith("{") && text.length < 4096) {
                try { rejection = JSON.parse(text); } catch { /* The page may display an HTML error. */ }
            }
            const message = typeof rejection?.msg === "string" ? rejection.msg : text.slice(0, 300);
            if (/(暂无权限|权限不足|无权访问|无访问权限)/.test(message)) {
                const error = new Error("平台拒绝打开办理表单。");
                error.kind = "handling-access-denied";
                if (/^\d{1,6}$/.test(String(rejection?.code))) error.platformCode = String(rejection.code);
                throw error;
            }
        }
        if (!pending || String(pending.status) !== "27" || pending.runWay !== "jy" ||
            page.isInviteOper === true || pending.syWorkOrderCode) {
            throw new Error("当前页面并非此流程的待处理工单。");
        }

        // The form's hidden item field can contain a stale value. Check the actual
        // order model against the matched list row and the outgoing order number against the form.
        const matching = pending.id === input.handlingId && pending.workOrderCode === input.number &&
            String(pending.currentAgent) === input.handlerId && String(pending.liaison) === input.senderId &&
            matchesDraft(pending, input.draft) && read(doc, "#workOrderCode") === input.number;
        if (!matching) {
            throw new Error("工单详情与所选 Excel 行不一致，已停止填入处理备注。");
        }

        const operation = doc.querySelector('input[name="processType"][value="12"]');
        if (!visible(operation)) throw new Error("当前账号或工单未显示办结处理。");
        if (!operation.checked) operation.click();

        const opinion = doc.querySelector('input[name="processType2"][value="5"]');
        const remark = doc.getElementById("inviteRemark");
        if (!visible(opinion) || !visible(remark)) {
            throw new Error("处理意见或备注控件不可用。");
        }
        if (!opinion.checked) opinion.click();
        remark.value = input.draft.remark;

        if (!operation.checked || !opinion.checked || remark.value !== normalizeLines(input.draft.remark)) {
            throw new Error("未能回读处理类型、处理意见及备注。");
        }
        return { number: input.number, handlingId: input.handlingId };
    }

    if (command === "verifyDetail") {
        const page = findPage(orders + "/viewNew/" + input.number);
        const doc = page.document;
        const numbers = [...doc.querySelectorAll(".tableDiv > div")]
            .map(node => /^工单编号\s*[：:]\s*(\d{13})$/.exec(node.innerText.trim())?.[1])
            .filter(Boolean);
        const matchesOrder = numbers.length === 1 && numbers[0] === input.number;
        const headings = [...doc.querySelectorAll(".vertical-timeline-block > .vertical-timeline-content > h2")];
        const latestHandling = headings.findLast(node => node.innerText.trim() === "工单处理")?.parentElement;
        const opinions = [...(latestHandling?.querySelectorAll(":scope > p") ?? [])]
            .map(node => /^处理意见\s*[：:]\s*(.*?)\s*[。.]?$/.exec(node.innerText.trim())?.[1])
            .filter(opinion => opinion !== undefined);
        const agreed = opinions.length === 1 && opinions[0] === "同意";
        return { matchesOrder, agreed };
    }

    throw new Error("未知预检动作。");
}
