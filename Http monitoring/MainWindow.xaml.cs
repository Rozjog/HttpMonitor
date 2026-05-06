using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace HttpMonitorSystem
{
    public partial class MainWindow : Window
    {
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private int _getCount = 0;
        private int _postCount = 0;
        private readonly ConcurrentDictionary<string, string> _messages = new();
        private readonly HttpClient _httpClient = new HttpClient();

        // Хранение логов
        private class LogEntry
        {
            public DateTime Timestamp { get; set; }
            public string Method { get; set; } = "";
            public string Url { get; set; } = "";
            public int StatusCode { get; set; }
            public string StatusText { get; set; } = "";
            public string? Body { get; set; }
            public string RawLog { get; set; } = "";
        }

        private readonly List<LogEntry> _allLogs = new();

        // Для графика нагрузки
        private class RequestRecord
        {
            public DateTime Timestamp { get; set; }
            public string Method { get; set; } = "";
            public int StatusCode { get; set; }
        }

        private readonly List<RequestRecord> _requestHistory = new();
        private bool _isMinuteView = true;

        public MainWindow()
        {
            InitializeComponent();
            PlotView.Model = new PlotModel { Title = "График нагрузки" };
        }

        // ==================== HTTP СЕРВЕР ====================

        private async void StartServer_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(ServerPortTextBox.Text, out int port) || port < 1 || port > 65535)
            {
                LogServerMessage($"ОШИБКА: Некорректный порт {ServerPortTextBox.Text} (1-65535)");
                return;
            }

            if (_listener != null && _listener.IsListening)
            {
                LogServerMessage("Сервер уже запущен");
                return;
            }

            try
            {
                _cts = new CancellationTokenSource();
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();

                LogServerMessage($"Сервер успешно запущен на порту {port}");

                _ = Task.Run(() => ProcessRequestsAsync(_cts.Token));
            }
            catch (Exception ex)
            {
                LogServerMessage($"ОШИБКА при запуске сервера: {ex.Message}");
            }
        }

        private async Task ProcessRequestsAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    _ = Task.Run(() => HandleRequestAsync(context));
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        LogServerMessage($"Ошибка обработки запроса: {ex.Message}");
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;

            string method = request.HttpMethod;
            string url = request.Url?.ToString() ?? "";
            string path = request.Url?.AbsolutePath ?? ""; // ← ЭТО ДОБАВИТЬ!
            int statusCode = 200;
            string statusText = "OK";

            // ===== ТЕСТОВЫЙ ТРИГГЕР ДЛЯ 500 ОШИБКИ =====
            if (path == "/dividebyzero")
            {
                int zero = 0;
                int result = 100 / zero; // DivideByZeroException -> 500
            }
            // ============================================

            // Читаем тело запроса для POST
            string requestBody = "";
            if (method == "POST")
            {
                using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
                requestBody = await reader.ReadToEndAsync();
            }

            string responseString = "";

            try
            {
                if (method == "GET")
                {
                    Interlocked.Increment(ref _getCount);
                    responseString = JsonSerializer.Serialize(new
                    {
                        status = "OK",
                        getRequests = _getCount,
                        postRequests = _postCount,
                        timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    });
                    statusCode = 200;
                    statusText = "OK";
                }
                else if (method == "POST")
                {
                    Interlocked.Increment(ref _postCount);

                    if (string.IsNullOrEmpty(requestBody))
                    {
                        responseString = JsonSerializer.Serialize(new { error = "Empty request body" });
                        statusCode = 400;
                        statusText = "Bad Request";
                    }
                    else
                    {
                        try
                        {
                            var json = JsonSerializer.Deserialize<Dictionary<string, string>>(requestBody);
                            if (json != null && json.ContainsKey("message"))
                            {
                                string id = Guid.NewGuid().ToString();
                                _messages[id] = json["message"];
                                responseString = JsonSerializer.Serialize(new { id = id, message = json["message"] });
                                statusCode = 201;
                                statusText = "Created";
                            }
                            else
                            {
                                responseString = JsonSerializer.Serialize(new { error = "Invalid JSON. Expected { \"message\": \"text\" }" });
                                statusCode = 400;
                                statusText = "Bad Request";
                            }
                        }
                        catch (JsonException)
                        {
                            responseString = JsonSerializer.Serialize(new { error = "Invalid JSON format" });
                            statusCode = 400;
                            statusText = "Bad Request";
                        }
                    }
                }
                else
                {
                    responseString = JsonSerializer.Serialize(new { error = "Method not allowed" });
                    statusCode = 405;
                    statusText = "Method Not Allowed";
                }
            }
            catch (Exception ex)
            {
                responseString = JsonSerializer.Serialize(new { error = ex.Message });
                statusCode = 500;
                statusText = "Internal Server Error";
            }

            // Отправляем ответ
            byte[] buffer = Encoding.UTF8.GetBytes(responseString);
            response.StatusCode = statusCode;
            response.ContentType = "application/json";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            response.OutputStream.Close();

            // Логируем запрос
            string logMessage = $"{DateTime.Now:HH:mm:ss} [{method}] {url} -> {statusCode} {statusText}";
            if (!string.IsNullOrEmpty(requestBody))
                logMessage += $" Body: {requestBody}";

            LogServerMessage(logMessage, method, statusCode, statusText, url, requestBody);
            RecordRequest(DateTime.Now, method, statusCode);

            // Обновляем статистику и график
            await Dispatcher.InvokeAsync(() =>
            {
                StatsTextBlock.Text = $"GET: {_getCount} | POST: {_postCount} | Всего: {_getCount + _postCount}";
                UpdateGraph();
            });
        }

        private void LogServerMessage(string msg, string method = "", int statusCode = 0, string statusText = "", string url = "", string body = "")
        {
            var logEntry = new LogEntry
            {
                Timestamp = DateTime.Now,
                Method = method,
                Url = url,
                StatusCode = statusCode,
                StatusText = statusText,
                Body = body,
                RawLog = msg
            };

            _allLogs.Add(logEntry);

            Dispatcher.Invoke(() =>
            {
                ServerLogTextBox.AppendText(msg + Environment.NewLine);
                ServerLogTextBox.ScrollToEnd();
                UpdateFilteredLogs();
            });

            SaveLogToFile(msg);
        }

        private void RecordRequest(DateTime timestamp, string method, int statusCode)
        {
            _requestHistory.Add(new RequestRecord
            {
                Timestamp = timestamp,
                Method = method,
                StatusCode = statusCode
            });

            // Очищаем старые записи (старше 24 часов)
            var cutoff = DateTime.Now.AddHours(-24);
            _requestHistory.RemoveAll(r => r.Timestamp < cutoff);
        }

        private void SaveLogToFile(string log)
        {
            try
            {
                string logFile = $"logs_{DateTime.Now:yyyyMMdd}.txt";
                File.AppendAllText(logFile, log + Environment.NewLine);
            }
            catch { }
        }

        // ==================== ФИЛЬТРАЦИЯ ЛОГОВ ====================

        private void ApplyFilter_Click(object sender, RoutedEventArgs e)
        {
            UpdateFilteredLogs();
        }

        private void ClearFilter_Click(object sender, RoutedEventArgs e)
        {
            LogTypeFilterComboBox.SelectedIndex = 0;
            LogStatusFilterComboBox.SelectedIndex = 0;
            UpdateFilteredLogs();
        }

        private void UpdateFilteredLogs()
        {
            string typeFilter = (LogTypeFilterComboBox.SelectedItem as ComboBoxItem)?.Content.ToString() ?? "Все";
            string statusFilter = (LogStatusFilterComboBox.SelectedItem as ComboBoxItem)?.Content.ToString() ?? "Все";

            var filtered = _allLogs.AsEnumerable();

            if (typeFilter != "Все")
            {
                filtered = filtered.Where(log => log.Method == typeFilter);
            }

            if (statusFilter != "Все")
            {
                int statusCode = ExtractStatusCode(statusFilter);
                if (statusCode > 0)
                {
                    filtered = filtered.Where(log => log.StatusCode == statusCode);
                }
            }

            if (!filtered.Any())
            {
                FilteredLogTextBox.Text = $"Нет записей по фильтру:\nТип: {typeFilter}\nСтатус: {statusFilter}";
                return;
            }

            var result = new StringBuilder();
            result.AppendLine($"=== Фильтр: Тип={typeFilter}, Статус={statusFilter} ===\n");

            foreach (var log in filtered)
            {
                result.AppendLine($"[{log.Timestamp:HH:mm:ss}] {log.Method} {log.Url} -> {log.StatusCode} {log.StatusText}");
                if (!string.IsNullOrEmpty(log.Body))
                    result.AppendLine($"  Body: {log.Body}");
            }

            result.AppendLine($"\nНайдено записей: {filtered.Count()}");
            FilteredLogTextBox.Text = result.ToString();
        }

        private int ExtractStatusCode(string statusFilter)
        {
            var parts = statusFilter.Split(' ');
            if (parts.Length > 0 && int.TryParse(parts[0], out int code))
                return code;
            return 0;
        }

        // ==================== ГРАФИК НАГРУЗКИ (OxyPlot) ====================

        private void PeriodChanged_Click(object sender, RoutedEventArgs e)
        {
            _isMinuteView = MinuteRadio.IsChecked == true;
            UpdateGraph();
        }

        private void RefreshGraph_Click(object sender, RoutedEventArgs e)
        {
            UpdateGraph();
        }

        private void UpdateGraph()
        {
            var plotModel = new PlotModel { Title = _isMinuteView ? "Нагрузка по минутам" : "Нагрузка по часам" };

            var series = new LineSeries
            {
                Title = "Количество запросов",
                Color = OxyColors.Blue,
                StrokeThickness = 2,
                MarkerType = MarkerType.Circle,
                MarkerSize = 3
            };

            // Используем LinearAxis для X (просто номер точки)
            plotModel.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Title = "Кол-во запросов", Minimum = 0 });

            // Ось X с категориями (текстовыми метками)
            var categoryAxis = new CategoryAxis
            {
                Position = AxisPosition.Bottom,
                Title = "Время"
            };

            plotModel.Axes.Add(categoryAxis);

            if (_isMinuteView)
            {
                var minuteGroups = _requestHistory
                    .GroupBy(r => new DateTime(r.Timestamp.Year, r.Timestamp.Month, r.Timestamp.Day, r.Timestamp.Hour, r.Timestamp.Minute, 0))
                    .OrderBy(g => g.Key)
                    .Select(g => new { Time = g.Key, Count = g.Count() })
                    .ToList();

                foreach (var group in minuteGroups)
                {
                    series.Points.Add(new DataPoint(series.Points.Count, group.Count));
                    categoryAxis.Labels.Add(group.Time.ToString("HH:mm"));
                }

                if (minuteGroups.Any())
                {
                    plotModel.Title += $" (макс: {minuteGroups.Max(g => g.Count)})";
                }
            }
            else
            {
                var hourGroups = _requestHistory
                    .GroupBy(r => new DateTime(r.Timestamp.Year, r.Timestamp.Month, r.Timestamp.Day, r.Timestamp.Hour, 0, 0))
                    .OrderBy(g => g.Key)
                    .Select(g => new { Time = g.Key, Count = g.Count() })
                    .ToList();

                foreach (var group in hourGroups)
                {
                    series.Points.Add(new DataPoint(series.Points.Count, group.Count));
                    categoryAxis.Labels.Add(group.Time.ToString("dd.MM HH:00"));
                }

                if (hourGroups.Any())
                {
                    plotModel.Title += $" (макс: {hourGroups.Max(g => g.Count)})";
                }
            }

            plotModel.Series.Add(series);
            PlotView.Model = plotModel;
        }

        // ==================== HTTP КЛИЕНТ ====================

        private async void SendRequest_Click(object sender, RoutedEventArgs e)
        {
            string url = ClientUrlTextBox.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                ClientResponseTextBox.Text = "Ошибка: URL не может быть пустым";
                return;
            }

            string method = (ClientMethodComboBox.SelectedItem as ComboBoxItem)?.Content.ToString() ?? "GET";
            string body = ClientBodyTextBox.Text;

            using var httpClient = new HttpClient();
            httpClient.Timeout = TimeSpan.FromSeconds(30);
            httpClient.DefaultRequestHeaders.Add("User-Agent", "HttpMonitorSystem-App/1.0");
            httpClient.DefaultRequestHeaders.Add("Accept", "application/json");

            try
            {
                ClientResponseTextBox.Text = "Отправка запроса...";

                HttpResponseMessage response;
                if (method == "GET")
                {
                    response = await httpClient.GetAsync(url);
                }
                else
                {
                    var content = new StringContent(body, Encoding.UTF8, "application/json");
                    response = await httpClient.PostAsync(url, content);
                }

                string responseBody = await response.Content.ReadAsStringAsync();

                string formattedResponse = $"Status: {(int)response.StatusCode} {response.StatusCode}\n";
                formattedResponse += $"URL: {url}\n";
                formattedResponse += $"Method: {method}\n";
                formattedResponse += new string('-', 50) + "\n";

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(responseBody);
                    formattedResponse += JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
                }
                catch
                {
                    formattedResponse += responseBody;
                }

                ClientResponseTextBox.Text = formattedResponse;

                LogServerMessage(
                    $"[CLIENT] {method} {url} -> {(int)response.StatusCode} {response.StatusCode}",
                    method,
                    (int)response.StatusCode,
                    response.StatusCode.ToString(),
                    url,
                    body
                );
            }
            catch (TaskCanceledException)
            {
                ClientResponseTextBox.Text = "Ошибка: Превышен таймаут (30 сек).\n\nПроверьте интернет-соединение";
            }
            catch (HttpRequestException ex)
            {
                ClientResponseTextBox.Text = $"Ошибка HTTP: {ex.Message}\n\nПроверьте URL и доступность сервера";
            }
            catch (Exception ex)
            {
                ClientResponseTextBox.Text = $"Ошибка: {ex.Message}";
            }
        }

        // ==================== ЗАКРЫТИЕ ====================

        protected override void OnClosed(EventArgs e)
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
            _httpClient.Dispose();
            base.OnClosed(e);
        }
    }
}