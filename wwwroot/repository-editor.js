window.codeBadgerEditor = {
    render: function (host, source, filePath) {
        if (!host) return;
        const code = host.querySelector(".repository-code-highlight code");
        const gutter = host.querySelector(".repository-code-gutter code");
        const input = host.querySelector(".repository-code-input");
        if (!code || !gutter || !input) return;

        const extension = (filePath.split(".").pop() || "").toLowerCase();
        const markup = ["html", "htm", "razor"].includes(extension);
        const keywords = markup
            ? /^(?:async|await|class|const|else|export|extends|false|for|function|if|import|in|interface|let|new|null|private|public|return|static|this|true|typeof|var|void|while|yield|@code|@inject|@page|@using)$/
            : /^(?:abstract|as|async|await|bool|break|case|catch|char|class|const|continue|decimal|default|delegate|do|double|else|enum|event|export|extends|false|final|finally|float|for|foreach|function|get|if|implements|import|in|instanceof|int|interface|internal|is|let|long|namespace|new|null|of|override|package|params|private|protected|public|readonly|return|set|short|static|string|struct|switch|this|throw|true|try|typeof|using|var|void|while)$/;
        const token = /(\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->|@\*[\s\S]*?\*@|\/\/[^\n]*|#[^\n]*|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`|<\/?[A-Za-z][^<>]*?>|\b\d+(?:\.\d+)?\b|@?[A-Za-z_$][\w$@]*)/g;
        const escape = text => text.replace(/[&<>"']/g, character => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[character]));
        let result = "";
        let last = 0;
        for (const match of source.matchAll(token)) {
            const value = match[0];
            result += escape(source.slice(last, match.index));
            let kind = "";
            if (/^(?:\/\*|\/\/|<!--|@\*)/.test(value) || (value.startsWith("#") && !markup)) kind = "comment";
            else if (/^["'`]/.test(value)) kind = "string";
            else if (/^<\/?[A-Za-z]/.test(value)) kind = "tag";
            else if (/^\d/.test(value)) kind = "number";
            else if (keywords.test(value)) kind = "keyword";
            else if (/^[A-Z]/.test(value)) kind = "type";
            result += kind ? `<span class="syntax-${kind}">${escape(value)}</span>` : escape(value);
            last = match.index + value.length;
        }
        result += escape(source.slice(last));
        code.innerHTML = result + (source.endsWith("\n") ? " " : "");
        const lineCount = Math.max(1, source.split("\n").length);
        gutter.innerHTML = Array.from({ length: lineCount }, (_, index) => `<span>${index + 1}</span>`).join("");
        gutter.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollTop = input.scrollTop;
        code.parentElement.scrollLeft = input.scrollLeft;
    },
    syncScroll: function (host) {
        const input = host?.querySelector(".repository-code-input");
        const pre = host?.querySelector(".repository-code-highlight");
        const gutter = host?.querySelector(".repository-code-gutter");
        if (input && pre && gutter) {
            pre.scrollTop = input.scrollTop;
            pre.scrollLeft = input.scrollLeft;
            gutter.scrollTop = input.scrollTop;
        }
    },
    setFolderExpansion: function (host, action) {
        if (!host) return;
        host.querySelectorAll(".repository-editor-tree details").forEach(folder => {
            folder.open = action === "expand";
        });
    }
};
