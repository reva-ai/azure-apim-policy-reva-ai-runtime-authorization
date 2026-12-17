// The parts of API Management's policy-expression `context` the policy uses,
// shaped like the real interfaces so the expressions compile unchanged.
// https://learn.microsoft.com/azure/api-management/api-management-policy-expressions#ContextVariables
using Newtonsoft.Json.Linq;

namespace Apim
{
    public interface IUrl
    {
        string Host { get; }
        string Path { get; }
        int Port { get; }
        string Scheme { get; }
        string QueryString { get; }
    }

    public interface IMessageBody
    {
        T As<T>(bool preserveContent = false);
    }

    public interface IApi
    {
        string Id { get; }
        string Name { get; }
        string Path { get; }
        IUrl ServiceUrl { get; }
    }

    public interface IRequest
    {
        IMessageBody Body { get; }
        IReadOnlyDictionary<string, string[]> Headers { get; }
        string IpAddress { get; }
        IReadOnlyDictionary<string, string> MatchedParameters { get; }
        string Method { get; }
        IUrl OriginalUrl { get; }
        IUrl Url { get; }
    }

    public interface IResponse
    {
        IMessageBody Body { get; }
        IReadOnlyDictionary<string, string[]> Headers { get; }
        int StatusCode { get; }
        string StatusReason { get; }
    }

    public interface IProxyRequestContext
    {
        IApi Api { get; }
        IRequest Request { get; }
        IResponse Response { get; }
        Guid RequestId { get; }
        IReadOnlyDictionary<string, object> Variables { get; }
    }

    public static class ContextExtensions
    {
        // context.Request.Headers.GetValueOrDefault(name, default): values joined with ",".
        public static string GetValueOrDefault(this IReadOnlyDictionary<string, string[]> headers, string headerName, string defaultValue)
        {
            foreach (var kv in headers)
            {
                if (string.Equals(kv.Key, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Join(",", kv.Value);
                }
            }
            return defaultValue;
        }

        public static string GetValueOrDefault(this IReadOnlyDictionary<string, string[]> headers, string headerName)
        {
            return headers.GetValueOrDefault(headerName, null);
        }

        // context.Variables.GetValueOrDefault<T>(name, default)
        public static T GetValueOrDefault<T>(this IReadOnlyDictionary<string, object> variables, string variableName, T defaultValue)
        {
            if (variables.TryGetValue(variableName, out var value) && value is T t)
            {
                return t;
            }
            return defaultValue;
        }

        public static T GetValueOrDefault<T>(this IReadOnlyDictionary<string, object> variables, string variableName)
        {
            return variables.GetValueOrDefault(variableName, default(T));
        }
    }
}

namespace RevaApim.Harness
{
    using Apim;

    public sealed class Url : IUrl
    {
        public Url(string absolute)
        {
            var u = new Uri(absolute);
            Host = u.Host;
            Path = Uri.UnescapeDataString(u.AbsolutePath);
            Port = u.Port;
            Scheme = u.Scheme;
            QueryString = u.Query;
        }

        public string Host { get; }
        public string Path { get; }
        public int Port { get; }
        public string Scheme { get; }
        public string QueryString { get; }
    }

    // A body read the way the gateway reads it. preserveContent=false consumes
    // it, as in API Management: a second read without it gets nothing.
    public sealed class MessageBody : IMessageBody
    {
        private string _text;

        public MessageBody(string text) { _text = text; }

        public int Reads { get; private set; }

        public string Peek() => _text;

        public T As<T>(bool preserveContent = false)
        {
            Reads++;
            var text = _text;
            if (!preserveContent) { _text = ""; }
            object result;
            if (typeof(T) == typeof(string)) { result = text; }
            else if (typeof(T) == typeof(byte[])) { result = System.Text.Encoding.UTF8.GetBytes(text ?? ""); }
            else if (typeof(T) == typeof(JToken)) { result = JToken.Parse(text); }
            else if (typeof(T) == typeof(JObject)) { result = JObject.Parse(text); }
            else if (typeof(T) == typeof(JArray)) { result = JArray.Parse(text); }
            else { throw new NotSupportedException("As<" + typeof(T).Name + ">"); }
            return (T)result;
        }
    }

    public sealed class Api : IApi
    {
        public string Id { get; set; } = "test-api";
        public string Name { get; set; } = "Test API";
        public string Path { get; set; } = "";
        public IUrl ServiceUrl { get; set; }
    }

    public sealed class Request : IRequest
    {
        public IMessageBody Body { get; set; }
        public Dictionary<string, string[]> HeaderStore { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string[]> Headers => HeaderStore;
        public string IpAddress { get; set; } = "203.0.113.7";
        public Dictionary<string, string> MatchedParameterStore { get; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> MatchedParameters => MatchedParameterStore;
        public string Method { get; set; } = "POST";
        public IUrl OriginalUrl { get; set; }
        public IUrl Url { get; set; }
    }

    public sealed class Response : IResponse
    {
        public IMessageBody Body { get; set; }
        public Dictionary<string, string[]> HeaderStore { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string[]> Headers => HeaderStore;
        public int StatusCode { get; set; } = 200;
        public string StatusReason { get; set; } = "OK";
    }

    public sealed class Context : IProxyRequestContext
    {
        public Api ApiStore { get; set; } = new Api();
        public IApi Api => ApiStore;
        public Request RequestStore { get; set; } = new Request();
        public IRequest Request => RequestStore;
        public Response ResponseStore { get; set; }
        public IResponse Response => ResponseStore;
        public Guid RequestId { get; set; } = Guid.NewGuid();
        public Dictionary<string, object> VariableStore { get; } = new Dictionary<string, object>();
        public IReadOnlyDictionary<string, object> Variables => VariableStore;
    }
}
