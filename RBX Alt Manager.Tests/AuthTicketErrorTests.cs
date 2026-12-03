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
        public async Task NoAnswer_IsAConnectionFailure()
        {
            RestResponse R = await new RestClient("http://127.0.0.1:9").ExecuteAsync(new RestRequest("/", Method.Post));

            StringAssert.Contains(Account.DescribeFailure(R), "did not complete");
        }
    }
}
