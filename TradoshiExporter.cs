#region Using declarations
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

// Tradoshi Exporter — add-on NinjaScript qui POUSSE automatiquement les exécutions
// vers Tradoshi (auto-sync futures GRATUIT ; aucune API payante, aucun mot de passe).
//
// À chaque exécution (fill), l'add-on envoie un petit JSON à l'endpoint Tradoshi,
// authentifié par le PUSH TOKEN du trader. Il envoie aussi tout l'historique au
// démarrage (backfill), une seule fois : l'endpoint est idempotent (execution_id
// unique), un rejeu ne crée pas de doublon.
//
// CONFIG : un fichier texte « tradoshi.txt » dans le dossier NinjaTrader 8 de
// l'utilisateur (Documents\NinjaTrader 8\tradoshi.txt), 2 lignes :
//     url=https://<projet>.supabase.co/functions/v1/ninjatrader-ingest
//     token=tsh_XXXXXXXX
// (l'app Tradoshi affiche ces 2 valeurs à la création de la connexion.)
//
// Lecture seule côté Tradoshi : cet add-on n'envoie QUE des données, il ne passe
// jamais d'ordre.
namespace NinjaTrader.NinjaScript.AddOns
{
    public class TradoshiExporter : NinjaTrader.NinjaScript.AddOnBase
    {
        // Version envoyée à CHAQUE envoi : c'est le seul moyen de savoir, côté Tradoshi,
        // qui tourne sur quelle version — et de distinguer « ce trader n'a pas encore
        // tradé » de « son add-on n'a jamais démarré ». À incrémenter à chaque livraison.
        private const string VERSION = "1.2.0";

        private string endpointUrl;
        private string pushToken;
        private List<string> onlyAccounts;   // filtre facultatif (ligne accounts= de tradoshi.txt)
        private readonly HashSet<string> sent = new HashSet<string>();      // anti-doublon en session
        private readonly List<Account> hooked = new List<Account>();
        private DispatcherTimer connectTimer;
        private DispatcherTimer accountTimer;
        private bool backfilled;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name        = "TradoshiExporter";
                Description = "Envoie automatiquement tes exécutions vers Tradoshi (journal de trading).";
            }
            else if (State == State.Configure)
            {
                LoadConfig();
            }
            else if (State == State.Active)
            {
                if (string.IsNullOrEmpty(endpointUrl) || string.IsNullOrEmpty(pushToken))
                {
                    Log("Tradoshi: configuration manquante (Documents\\NinjaTrader 8\\tradoshi.txt).", LogLevel.Warning);
                    return;
                }
                // TLS 1.2 (certains environnements NinjaTrader ne l'activent pas par défaut).
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
                // Les comptes ne sont pas tous prêts à State.Active : on attend via un timer.
                connectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                connectTimer.Tick += (o, e) => HookAccounts();
                connectTimer.Start();
                // Instantané de compte régulier : c'est lui qui prouve que la connexion
                // est vivante quand le trader n'a encore passé aucun ordre, et qui tient
                // le capital à jour dans Tradoshi entre deux trades.
                accountTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
                accountTimer.Tick += (o, e) => PostAccounts();
                accountTimer.Start();
                HookAccounts();
            }
            else if (State == State.Terminated)
            {
                if (connectTimer != null) { connectTimer.Stop(); connectTimer = null; }
                if (accountTimer != null) { accountTimer.Stop(); accountTimer = null; }
                foreach (Account a in hooked)
                {
                    try { a.ExecutionUpdate -= OnExecutionUpdate; } catch { }
                }
                hooked.Clear();
            }
        }

        private void LoadConfig()
        {
            try
            {
                string path = Path.Combine(
                    Core.Globals.UserDataDir, "tradoshi.txt"); // = Documents\NinjaTrader 8\
                if (!File.Exists(path)) return;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
                        endpointUrl = line.Substring(4).Trim();
                    else if (line.StartsWith("token=", StringComparison.OrdinalIgnoreCase))
                        pushToken = line.Substring(6).Trim();
                    // Facultatif : « accounts=Sim101,APEX-12345 » restreint l'export à ces
                    // comptes. Absent = TOUS les comptes NinjaTrader sont exportés, ce qui
                    // est le bon défaut pour un trader qui n'en a qu'un.
                    else if (line.StartsWith("accounts=", StringComparison.OrdinalIgnoreCase))
                    {
                        var names = new List<string>();
                        foreach (string n in line.Substring(9).Split(','))
                            if (n.Trim().Length > 0) names.Add(n.Trim());
                        if (names.Count > 0) onlyAccounts = names;
                    }
                }
            }
            catch (Exception ex) { Log("Tradoshi: lecture config impossible: " + ex.Message, LogLevel.Warning); }
        }

        // Abonne l'add-on aux comptes disponibles + envoie l'historique une fois.
        private void HookAccounts()
        {
            lock (Account.All)
            {
                foreach (Account a in Account.All)
                {
                    if (hooked.Contains(a)) continue;
                    if (!Exported(a)) continue;
                    a.ExecutionUpdate += OnExecutionUpdate;
                    hooked.Add(a);
                }
            }
            if (!backfilled && hooked.Count > 0)
            {
                backfilled = true;
                Backfill();
                PostAccounts(); // même sans le moindre trade, la connexion doit se manifester
            }
        }

        // Ce compte doit-il être exporté ? Oui par défaut ; non s'il n'est pas dans la
        // liste « accounts= » quand celle-ci existe.
        private bool Exported(Account a)
        {
            if (onlyAccounts == null) return true;
            foreach (string n in onlyAccounts)
                if (string.Equals(n, a.Name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Envoie l'état des comptes (nom, capital, P&L réalisé). Sans ça, un trader qui
        // installe l'add-on et n'a pas encore tradé ne voit RIEN dans Tradoshi et croit
        // que l'installation a échoué.
        private void PostAccounts()
        {
            try
            {
                var parts = new List<string>();
                lock (Account.All)
                {
                    foreach (Account a in hooked)
                    {
                        double cash = 0, realized = 0;
                        try { cash = a.Get(AccountItem.CashValue, Currency.UsDollar); } catch { }
                        try { realized = a.Get(AccountItem.RealizedProfitLoss, Currency.UsDollar); } catch { }
                        var sb = new StringBuilder();
                        sb.Append('{');
                        sb.Append("\"name\":").Append(JsonStr(a.Name)).Append(',');
                        sb.Append("\"cashValue\":").Append(JsonNum(cash)).Append(',');
                        sb.Append("\"realizedPnl\":").Append(JsonNum(realized)).Append(',');
                        sb.Append("\"currency\":\"USD\"");
                        sb.Append('}');
                        parts.Add(sb.ToString());
                    }
                }
                if (parts.Count == 0) return;
                Post("{\"addonVersion\":" + JsonStr(VERSION) + ",\"accounts\":[" + string.Join(",", parts) + "],\"executions\":[]}");
            }
            catch (Exception ex) { Log("Tradoshi: instantané de compte impossible (" + ex.Message + ").", LogLevel.Warning); }
        }

        // Envoi de tout l'historique connu (une seule fois au démarrage).
        private void Backfill()
        {
            var batch = new List<string>();
            lock (Account.All)
            {
                foreach (Account a in hooked)
                {
                    foreach (Execution e in a.Executions)
                    {
                        string j = ExecToJson(e);
                        if (j != null) batch.Add(j);
                    }
                }
            }
            if (batch.Count > 0) PostBatch(batch);
        }

        private void OnExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            if (e == null || e.Execution == null) return;
            string j = ExecToJson(e.Execution);
            if (j == null) return;
            PostBatch(new List<string> { j });
        }

        // Sérialise une exécution en JSON minimal (pas de dépendance JSON externe).
        private string ExecToJson(Execution e)
        {
            try
            {
                if (e == null || e.Instrument == null || e.Order == null) return null;
                if (sent.Contains(e.ExecutionId)) return null;
                sent.Add(e.ExecutionId);

                // Sens réel du fill (Buy/BuyToCover -> buy ; Sell/SellShort -> sell).
                string action = e.Order.OrderAction.ToString();
                string side = (action.IndexOf("Buy", StringComparison.OrdinalIgnoreCase) >= 0) ? "buy" : "sell";

                string instrument = e.Instrument.FullName;           // ex "MES 09-24"
                double price = e.Price;
                int qty = e.Quantity;
                double commission = e.Commission;
                string time = e.Time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

                var sb = new StringBuilder();
                sb.Append('{');
                sb.Append("\"executionId\":").Append(JsonStr(e.ExecutionId)).Append(',');
                sb.Append("\"instrument\":").Append(JsonStr(instrument)).Append(',');
                sb.Append("\"side\":").Append(JsonStr(side)).Append(',');
                sb.Append("\"qty\":").Append(qty).Append(',');
                sb.Append("\"price\":").Append(JsonNum(price)).Append(',');
                sb.Append("\"commission\":").Append(JsonNum(commission)).Append(',');
                sb.Append("\"time\":").Append(JsonStr(time));
                sb.Append('}');
                return sb.ToString();
            }
            catch { return null; }
        }

        // POST {"executions":[...]} en tâche de fond (ne bloque jamais l'UI NinjaTrader).
        private void PostBatch(List<string> execJson)
        {
            Post("{\"addonVersion\":" + JsonStr(VERSION) + ",\"executions\":[" + string.Join(",", execJson) + "]}");
        }

        private void Post(string body)
        {
            if (string.IsNullOrEmpty(endpointUrl) || string.IsNullOrEmpty(pushToken)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(endpointUrl);
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Headers["x-tradoshi-token"] = pushToken;
                    req.Timeout = 15000;
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = data.Length;
                    using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        if ((int)resp.StatusCode >= 300)
                            Log("Tradoshi: envoi refusé (HTTP " + (int)resp.StatusCode + ").", LogLevel.Warning);
                    }
                }
                catch (WebException wex)
                {
                    Log("Tradoshi: envoi impossible (" + wex.Message + ").", LogLevel.Warning);
                }
                catch (Exception ex)
                {
                    Log("Tradoshi: " + ex.Message, LogLevel.Warning);
                }
            });
        }

        private static string JsonStr(string s)
        {
            if (s == null) return "\"\"";
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        private static string JsonNum(double d)
        {
            return d.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
