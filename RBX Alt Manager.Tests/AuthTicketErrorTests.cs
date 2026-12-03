using Microsoft.VisualStudio.TestTools.UnitTesting;
using RestSharp;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Tests
{
    /// <summary>How a failed ticket request is described. RestSharp 110 marks any non-2xx answer as ResponseStatus.Error.</summary>
    [TestClass]
    public class AuthTicketErrorTests
    {
        [TestMethod]
        public async Task AnHttpRefusal_ShowsRobloxsStatusAndBody()
        {
            var Listener = new HttpListener();
            int Port = new System.Random().Next(40000, 60000);
            Listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            Listener.Start();

            try
            {
                Task Serve = Task.Run(async () =>
                {
                    var Ctx = await Listener.GetContextAsync();
                    Ctx.Response.StatusCode = 403;
                    byte[] Body = Encoding.UTF8.GetBytes("{\"errors\":[{\"code\":0,\"message\":\"Challenge is required\"}]}");
                    Ctx.Response.OutputStream.Write(Body, 0, Body.Length);
                    Ctx.Response.Close();
                });

                RestResponse R = await new RestClient($"http://127.0.0.1:{Port}").ExecuteAsync(new RestRequest("/v1/authentication-ticket/", Method.Post));

                string Text = Account.DescribeFailure(R);

                StringAssert.Contains(Text, "403");
                StringAssert.Contains(Text, "Challenge is required");
                Assert.IsFalse(Text.Contains("did not complete"));
            }
            finally { Listener.Stop(); }
        }

        [TestMethod]
        public async Task TicketRequest_SendsAJsonBody()
        {
            // Roblox answers 415 UnsupportedMediaType to a body-less POST /v1/authentication-ticket.
            var Listener = new HttpListener();
            int Port = new System.Random().Next(40000, 60000);
            Listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            Listener.Start();

            try
            {
                var Seen = new TaskCompletionSource<string>();

                _ = Task.Run(async () =>
                {
                    var Ctx = await Listener.GetContextAsync();
                    string Body = new System.IO.StreamReader(Ctx.Request.InputStream).ReadToEnd();
                    Seen.TrySetResult($"{Ctx.Request.HttpMethod}|{Ctx.Request.ContentType}|{Body}|{Ctx.Request.Headers["X-CSRF-TOKEN"]}");
                    Ctx.Response.Close();
                });

                var Acc = new Account { SecurityToken = "cookie" };
                await new RestClient($"http://127.0.0.1:{Port}").ExecuteAsync(Acc.TicketRequest("tok"));

                string[] Parts = (await Seen.Task).Split('|');

                Assert.AreEqual("POST", Parts[0]);
                StringAssert.StartsWith(Parts[1], "application/json");
                Assert.AreEqual("{}", Parts[2]);
                Assert.AreEqual("tok", Parts[3]);
            }
            finally { Listener.Stop(); }
        }

        [TestMethod]
        public async Task NoAnswer_IsAConnectionFailure()
        {
            RestResponse R = await new RestClient("http://127.0.0.1:9").ExecuteAsync(new RestRequest("/", Method.Post));

            StringAssert.Contains(Account.DescribeFailure(R), "did not complete");
        }
    }
}
