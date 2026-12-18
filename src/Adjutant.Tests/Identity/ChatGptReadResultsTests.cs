using Adjutant.HttpServer.Endpoints;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace Adjutant.Tests.Identity;

[TestClass]
public sealed class ChatGptReadResultsTests
{
    private static CallToolResult Text(string value) =>
        new() { Content = [new TextContentBlock { Text = value }] };

    [TestMethod]
    public void EmptyAndFailedReadsStayDistinct()
    {
        var empty = ChatGptReadResults.Format("get_emails", Text("""{"emails":[],"warnings":null}"""));
        Assert.AreEqual(0, empty.StructuredContent!.Value.GetProperty("emails").GetArrayLength());
        var failed = ChatGptReadResults.Format("get_emails",
            Text("""{"emails":[],"warnings":[{"accountId":"mail","error":"unavailable"}]}"""));
        Assert.AreNotEqual(((TextContentBlock)empty.Content[0]).Text, ((TextContentBlock)failed.Content[0]).Text);
        Assert.AreEqual(1, failed.StructuredContent!.Value.GetProperty("warnings").GetArrayLength());
    }

    [TestMethod]
    public void ErrorsAndOtherToolsPassThrough()
    {
        var error = Text("Not authorized");
        error.IsError = true;
        Assert.AreSame(error, ChatGptReadResults.Format("list_accounts", error));
        Assert.IsNull(error.StructuredContent);
        var other = Text("attachment");
        Assert.AreSame(other, ChatGptReadResults.Format("get_email_attachment", other));
        Assert.IsNull(other.StructuredContent);
    }

    [TestMethod]
    public void InvalidPayloadIsNotReportedAsAnEmptyList()
    {
        var error = Assert.ThrowsExactly<McpException>(() =>
            ChatGptReadResults.Format("list_accounts", Text("private invalid payload")));
        Assert.IsFalse(error.Message.Contains("private"));
        Assert.ThrowsExactly<McpException>(() =>
            ChatGptReadResults.Format("list_accounts", Text("""{"accounts":"[]"}""")));
    }
}
