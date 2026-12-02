(() => {
    if (window.top !== window || location.origin !== "https://zcps.rlsbt.zj.gov.cn" ||
        location.pathname !== "/yw/login") return;

    const attach = () => {
        if (!document.querySelector("#loginForm > .login_box #signupForm")) return;
        const style = document.createElement("style");
        style.id = "consultation-compact-login";
        style.textContent = `
            html, body {
                min-height: 100%; margin: 0 !important; background: #fff !important;
                overflow-x: hidden;
            }
            .signinpanel {
                width: 100% !important; margin: 0 auto !important; padding: 0 !important;
            }
            .signinpanel #loginForm {
                display: block !important; float: none; width: 100% !important; height: auto !important;
                margin: 0; padding: 0 !important; border: 0 !important; box-shadow: none !important;
            }
            #loginForm > :not(.login_box) { display: none !important; }
            #loginForm > .login_box {
                box-sizing: border-box; width: 100%; max-width: 440px; margin: 0 auto;
                padding: clamp(16px, 5vw, 28px) !important;
            }
            .login_box .login_box_title { margin: 4px 0 12px; }
            .login_box .btn { padding-inline: 0; gap: 6px; }
            .login_box .loginSpanList { font-size: clamp(12px, 3.5vw, 16px); white-space: nowrap; }
            .login_box .context { float: none; }
            .login_box .con { padding-top: 16px; }
            #signupForm { margin-top: 0 !important; }
            #signupForm .row.m-t {
                margin: 16px 0 0; display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr);
                gap: 12px; align-items: center;
            }
            #signupForm .row.m-t::before, #signupForm .row.m-t::after { display: none; }
            #signupForm .row.m-t > .col-xs-6 { float: none; width: auto; padding: 0; }
            #signupForm input.code { width: 100%; margin: 0; }
            #signupForm .imgcode { max-width: 100%; width: 100%; height: auto; display: block; }
            #signupForm .loginBtn { width: 100%; margin-top: clamp(24px, 8vh, 56px); }
            .login_box .con iframe { max-width: 100%; }
        `;
        document.head.append(style);
    };

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", attach, { once: true });
    } else {
        attach();
    }
})();
