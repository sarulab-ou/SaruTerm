using System.Text;
using SaruTerm.Mcp;

using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
{
    NewLine = "\n",
    AutoFlush = true
};
await new McpServer("SaruTerm.v1.").RunAsync(input, output);
