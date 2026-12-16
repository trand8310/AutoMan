namespace AutoMan.Desktop.Browser;

/// <summary>Served in the isolated debug context so the sample works without a running API.</summary>
public static class DebugSample
{
    public const string Address = "https://automan.invalid/form";
    public const string TaskJson = $$"""
        {
          "url": "{{Address}}",
          "steps": [
            {"action":"fill", "selector":"#name", "value":"AutoMan"},
            {"action":"click", "selector":"#preview"},
            {"action":"assertText", "selector":"#result",
             "value":"AutoMan"},
            {"action":"text", "selector":"#result"}
          ]
        }
        """;

    public const string Html = """
        <!doctype html>
        <html lang="zh-CN">
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>AutoMan · 本地表单</title>
        <link rel="icon" href="data:,">
        <style>
          * { box-sizing:border-box }
          body { margin:0; padding:32px 20px; background:#f2f6fc; color:#132844; font:15px 'Segoe UI','Microsoft YaHei UI',sans-serif }
          main { max-width:490px; margin:auto; padding:28px; border:1px solid #dfe7f3; border-radius:18px; background:#fff }
          strong { color:#1264f5; letter-spacing:1px }
          h1 { font-size:23px; margin:22px 0 8px }
          p { margin:0 0 28px; color:#5e718e; font-size:13px }
          input,button { width:100%; padding:12px; border:1px solid #cdd9ea; border-radius:8px; font:inherit }
          input { margin:8px 0 14px }
          button { color:white; background:#1264f5; cursor:pointer }
          output { display:block; margin-top:24px; padding:16px; border-radius:8px; background:#eaf2ff; overflow-wrap:anywhere }
          output.ready { background:#dcf8ef; color:#097959 }
        </style>
        <main>
          <strong>AutoMan</strong>
          <h1>Playwright 表单调试</h1>
          <p>本地示例，填写的内容仅在此页面显示。</p>
          <label>名称<input id="name" autocomplete="off" placeholder="输入名称"></label>
          <button id="preview">预览</button>
          <output id="result">等待预览</output>
        </main>
        <script>
          document.querySelector('#preview').onclick = () => {
            const result = document.querySelector('#result');
            result.textContent = document.querySelector('#name').value;
            result.classList.add('ready');
            console.log('预览已更新');
          };
        </script>
        </html>
        """;
}
