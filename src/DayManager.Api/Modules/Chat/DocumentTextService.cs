using System.Text;
using System.Text.RegularExpressions;
using PdfSharpCore.Pdf.Content;
using PdfSharpCore.Pdf.Content.Objects;
using PdfSharpCore.Pdf.IO;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// 读文件：把用户喂进来的资料（pdf / docx / 纯文本）解析成纯文本，交给 AI 提取关键信息、据此拆任务。
///
/// 【为什么解析放在后端而不是客户端】
/// 读文件是"把资料喂给 AI"的一环，AI 在后端，解析也放后端最省事：
/// 客户端只负责把文件传上来，解析和喂 AI 都不依赖客户端版本。
///
/// 【为什么 pdf 用 PdfSharpCore、docx 自己解析】
/// pdf 的文本提取靠 PdfSharpCore 遍历内容流里的 Tj/TJ 操作符；
/// docx 本质是 zip 包着 word/document.xml，用正则抓 w:t 标签就行，不必再引一个库。
/// </summary>
public static class DocumentTextService
{
    /// <summary>按扩展名解析成纯文本。返回可能为空（解析不出来或文件里没有文本）。</summary>
    public static string Extract(Stream stream, string extension)
    {
        return extension.TrimStart('.').ToLowerInvariant() switch
        {
            "pdf" => ExtractPdf(stream),
            "docx" => ExtractDocx(stream),
            _ => ExtractPlainText(stream)
        };
    }

    /// <summary>pdf → 文本：遍历每一页的内容流，抓 Tj / TJ 两个"显示文本"操作符。</summary>
    private static string ExtractPdf(Stream stream)
    {
        var sb = new StringBuilder();
        using var document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);

        foreach (var page in document.Pages)
        {
            var content = ContentReader.ReadContent(page);
            AppendText(content, sb);
            sb.Append('\n');
        }

        return sb.ToString().Trim();
    }

    private static void AppendText(CObject content, StringBuilder sb)
    {
        switch (content)
        {
            case COperator op when op.OpCode.Name == "Tj" || op.OpCode.Name == "TJ":
                foreach (var operand in op.Operands)
                {
                    if (operand is CString str)
                    {
                        sb.Append(str.Value);
                    }
                    else if (operand is CArray array)
                    {
                        foreach (var element in array)
                        {
                            if (element is CString arrayStr)
                            {
                                sb.Append(arrayStr.Value);
                            }
                        }
                    }
                }
                break;

            case CSequence seq:
                foreach (var item in seq)
                {
                    AppendText(item, sb);
                }
                break;
        }
    }

    /// <summary>docx → 文本：zip 里 word/document.xml 的 w:t 标签就是正文。</summary>
    private static string ExtractDocx(Stream stream)
    {
        using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
        var entry = archive.GetEntry("word/document.xml");
        if (entry is null)
        {
            return string.Empty;
        }

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var xml = reader.ReadToEnd();

        var sb = new StringBuilder();
        foreach (Match m in Regex.Matches(xml, "<w:t[^>]*>(.*?)</w:t>", RegexOptions.Singleline))
        {
            sb.Append(m.Groups[1].Value);
        }

        return sb.ToString().Trim();
    }

    /// <summary>纯文本（txt / md / 粘贴的文字）→ 原样返回。</summary>
    private static string ExtractPlainText(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }
}
