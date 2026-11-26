using DSharpPlus.Entities;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Torch.API;
using Torch.API.Plugins;
using Torch.Commands;

namespace SEDiscordBridge
{
    public class SEDBCommandHandler : CommandContext
    {
        /// <inheritdoc />
        public SEDBCommandHandler(ITorchBase torch, ITorchPlugin plugin, ulong steamIdSender, string rawArgs = null, List<string> args = null) :
            base(torch, plugin, steamIdSender, rawArgs, args)
        { }

        public event Action<DiscordChannel, string, string, string> OnResponse;
        public DiscordChannel ResponeChannel;

        private readonly StringBuilder _response = new StringBuilder();
        private CancellationTokenSource _cancelToken;

        /// <summary>
        /// Collects response lines and sends them as one message 500 ms after the last one.
        /// </summary>
        public override void Respond(string message, string sender = "Server", string font = "Blue")
        {
            CancellationToken token;
            lock (_response)
            {
                _response.AppendLine(message);

                // Restart the wait: the previous delay is cancelled and its continuation never runs.
                _cancelToken?.Cancel();
                _cancelToken = new CancellationTokenSource();
                token = _cancelToken.Token;
            }

            _ = Task.Delay(500, token)
                .ContinueWith(t =>
                {
                    string chunk;
                    lock (_response)
                    {
                        chunk = _response.ToString();
                        _response.Clear();
                    }

                    if (chunk.Length == 0)
                        return;

                    try
                    {
                        OnResponse?.Invoke(ResponeChannel, chunk, sender, font);
                    }
                    catch (Exception e)
                    {
                        // An exception here would vanish with the continuation task; log it instead.
                        SEDiscordBridgePlugin.Log.Error(e, "Could not send the command response to Discord");
                    }
                }, TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }
}
