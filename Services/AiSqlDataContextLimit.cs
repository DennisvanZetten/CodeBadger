using System.Text;

namespace CodeBadger.Services;

internal sealed class AiSqlDataTooLargeException : InvalidOperationException
{
    public AiSqlDataTooLargeException() : base("The requested data does not fit within the AI input limit. No partial data was sent.") { }
}

internal sealed class AiSqlDataContextLimit(int maximumCharacters)
{
    private readonly StringBuilder _value = new();
    public int Length => _value.Length;
    public void AppendLine(string text)
    {
        if (text.Length > maximumCharacters - _value.Length - Environment.NewLine.Length)
            throw new AiSqlDataTooLargeException();
        _value.AppendLine(text);
    }
    public override string ToString() => _value.ToString();
}
