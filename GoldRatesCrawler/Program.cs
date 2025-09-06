using System;
using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using System.Text.RegularExpressions;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;

class Program
{
    static void Main(string[] args)
    {
        DateTime startDate = new DateTime(2023, 1, 1);
        DateTime endDate = DateTime.Today;

        string csvPath = "D:\\Anil\\DotNet\\PushNotificationComponent\\GoldRatesCrawler\\gold_rates_mumbai.csv";

        // Ensure header if file doesn't exist - Fixed UTF-8 encoding with BOM
        if (!File.Exists(csvPath))
        {
            File.WriteAllText(csvPath, "Date,22K Gold (₹/10g),24K Gold (₹/10g),18K Gold (₹/10g),Silver (₹/1g),Silver (₹/1kg),Platinum (₹/1g),Platinum (₹/10g)\n", Encoding.UTF8);
        }

        // Split date range into chunks for parallel workers
        int workers = 1; // number of Chrome instances
        var allDates = Enumerable.Range(0, (endDate - startDate).Days + 1)
                                 .Select(d => startDate.AddDays(d))
                                 .ToList();

        var partitions = allDates
            .Select((date, index) => new { date, index })
            .GroupBy(x => x.index % workers)
            .Select(g => g.Select(x => x.date).ToList())
            .ToList();

        Parallel.ForEach(partitions, partition =>
        {
            var options = new ChromeOptions();
            options.AddArgument("--headless=new");
            options.AddArgument("--disable-gpu");
            options.AddArgument("--no-sandbox");
            options.AddArgument("--window-size=1920,1080");
            options.AddArgument("--disable-blink-features=AutomationControlled");
            options.AddArgument("--disable-web-security");
            options.AddArgument("--disable-features=VizDisplayCompositor");
            // Set UTF-8 encoding for Chrome
            options.AddArgument("--lang=en-US");
            options.AddArgument("--accept-lang=en-US,en;q=0.9");
            options.AddArgument("user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
                                "AppleWebKit/537.36 (KHTML, like Gecko) " +
                                "Chrome/140.0.0.0 Safari/537.36");

            using var driver = new ChromeDriver(options);

            // Set page encoding to UTF-8
            var executor = (IJavaScriptExecutor)driver;

            driver.Navigate().GoToUrl("https://www.goodreturns.in/gold-rates/mumbai.html");
            //Thread.Sleep(3000);

            // Ensure page is in UTF-8
            executor.ExecuteScript("document.charset = 'UTF-8';");

            foreach (var date in partition)
            {
                string dateStr = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                try
                {
                    // Run in-page script to trigger their AJAX
                    string script = @"
                        var dateVal = arguments[0];
                        var callback = arguments[arguments.length - 1];
                        try {
                            var dateInput = document.getElementById('gold-date-picker');
                            if (!dateInput) {
                                callback(JSON.stringify({ success: false, error: 'date_input_not_found' }));
                                return;
                            }
                            function fireEvents(el) {
                                el.focus();
                                el.value = dateVal;
                                el.dispatchEvent(new Event('input', { bubbles: true }));
                                el.dispatchEvent(new Event('change', { bubbles: true }));
                                el.dispatchEvent(new MouseEvent('click', { bubbles: true }));
                                el.blur();
                            }
                            fireEvents(dateInput);

                            setTimeout(function() {
                                try {
                                    var params = 'gr_db_dynamic_content=metal_past_price&date=' + encodeURIComponent(dateVal);
                                    var url = window.location.pathname + '?' + params;
                                    var xhr = new XMLHttpRequest();
                                    xhr.open('GET', url, true);
                                    xhr.setRequestHeader('X-Requested-With', 'XMLHttpRequest');
                                    xhr.setRequestHeader('X-OIGT-Header', 'GITPL');
                                    xhr.setRequestHeader('Accept-Charset', 'UTF-8');
                                    xhr.onreadystatechange = function() {
                                        if (xhr.readyState === 4) {
                                            callback(JSON.stringify({ success: true, status: xhr.status, response: xhr.responseText }));
                                        }
                                    };
                                    xhr.send();
                                } catch (xhrErr) {
                                    callback(JSON.stringify({ success: false, error: xhrErr.toString() }));
                                }
                            }, 700);
                        } catch (err) {
                            callback(JSON.stringify({ success: false, error: err.toString() }));
                        }
                    ";

                    var raw = executor.ExecuteAsyncScript(script, dateStr);
                    string jsonResult = raw as string ?? "{}";

                    // Parse the JSON response
                    string csvLine = ParseAndFormatResponse(dateStr, jsonResult);

                    // Safe append to CSV with proper UTF-8 encoding
                    lock (typeof(Program))
                    {
                        Console.WriteLine($"{dateStr}: {csvLine}");
                        File.AppendAllText(csvPath, csvLine, Encoding.UTF8);
                    }

                    // Random delay to avoid blocking
                    var rnd = new Random();
                    //Thread.Sleep(100);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"❌ Error on {dateStr}: {ex.Message}");

                    // Write error line to CSV
                    string errorLine = $"{dateStr},ERROR,ERROR,ERROR,ERROR,ERROR,ERROR,ERROR\n";
                    lock (typeof(Program))
                    {
                        File.AppendAllText(csvPath, errorLine, Encoding.UTF8);
                    }
                }
            }

            driver.Quit();
        });

        Console.WriteLine("✅ Done. Data appended to gold_rates_mumbai.csv");
    }

    public static string ParseAndFormatResponse(string dateStr, string jsonResponse)
    {
        try
        {
            // Parse the outer JSON response
            using JsonDocument outerDoc = JsonDocument.Parse(jsonResponse);
            JsonElement root = outerDoc.RootElement;

            if (!root.GetProperty("success").GetBoolean())
            {
                return $"{dateStr},ERROR,ERROR,ERROR,ERROR,ERROR,ERROR,ERROR\n";
            }

            string responseText = root.GetProperty("response").GetString();

            // Parse the inner JSON response
            using JsonDocument innerDoc = JsonDocument.Parse(responseText);
            JsonElement data = innerDoc.RootElement;

            // Extract values with fallbacks
            string gold22K = ExtractNumericValue(data, "gold_price_22K");
            string gold24K = ExtractNumericValue(data, "gold_price_24K");
            string gold18K = ExtractNumericValue(data, "gold_price_18K");

            // For silver and platinum, we need to check if they exist in the response
            string silver1g = ExtractNumericValue(data, "silver_price_1g") ?? "NA";
            string silver1kg = ExtractNumericValue(data, "silver_price_1kg") ?? "NA";
            string platinum1g = ExtractNumericValue(data, "platinum_price_1g") ?? "NA";
            string platinum10g = ExtractNumericValue(data, "platinum_price_10g") ?? "NA";

            return $"{dateStr},{gold22K},{gold24K},{gold18K},{silver1g},{silver1kg},{platinum1g},{platinum10g}\n";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ JSON parsing error for {dateStr}: {ex.Message}");
            return $"{dateStr},PARSE_ERROR,PARSE_ERROR,PARSE_ERROR,PARSE_ERROR,PARSE_ERROR,PARSE_ERROR,PARSE_ERROR\n";
        }
    }

    public static string ExtractNumericValue(JsonElement element, string propertyName)
    {
        try
        {
            if (element.TryGetProperty(propertyName, out JsonElement valueElement))
            {
                string value = valueElement.GetString();
                if (string.IsNullOrEmpty(value))
                    return "NA";

                // Extract only numeric characters (remove currency symbols, commas, etc.)
                string numericValue = Regex.Replace(value, @"[^\d]", "");
                return string.IsNullOrEmpty(numericValue) ? "NA" : numericValue;
            }
            return "NA";
        }
        catch
        {
            return "NA";
        }
    }

    public static string ConvertUnicodeEscapes(string input)
    {
        // Handle the specific Unicode escape sequences
        return Regex.Replace(input, @"\\u([0-9a-fA-F]{4})", match =>
        {
            string hex = match.Groups[1].Value;
            int codePoint = Convert.ToInt32(hex, 16);
            return char.ConvertFromUtf32(codePoint);
        });
    }
}