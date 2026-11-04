using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ControllerCounter
{
    // Each record contains interval deltas, not cumulative session counters.
    internal sealed class HistoryRecord
    {
        public DateTimeOffset Time;
        public double[] Values = new double[6];
        public string Application = "", WindowTitle = "";
        public double TotalMeters { get { return Values[0] + Values[1] + Values[2] + Values[3] * 0.5 + (Values[4] + Values[5]) / 96 * 0.0254; } }
    }

    internal static class HistoryTimeline
    {
        // Pixel spacing is per aggregation bucket, including missing buckets.
        public static double GetOffset(DateTimeOffset time, DateTimeOffset start, TimeSpan unit, double spacing)
        {
            if (unit.Ticks <= 0) throw new ArgumentOutOfRangeException("unit");
            if (spacing <= 0 || double.IsInfinity(spacing) || double.IsNaN(spacing))
                throw new ArgumentOutOfRangeException("spacing");
            return (time - start).Ticks / (double)unit.Ticks * spacing;
        }
    }

    internal sealed class HistoryChartData
    {
        private readonly double[][] intervalValues, cumulativeValues;
        private readonly double[] intervalMax = new double[7], cumulativeMax = new double[7];
        public readonly DateTimeOffset[] Times;
        public readonly double[] Buckets;
        public int Count { get { return Times.Length; } }

        // Build once per history refresh, never during a paint or resize.
        public HistoryChartData(IList<HistoryRecord> records, TimeSpan unit)
        {
            Times = new DateTimeOffset[records.Count];
            Buckets = new double[records.Count];
            intervalValues = new double[records.Count][];
            cumulativeValues = new double[records.Count][];
            var totals = new double[7];
            for (int row = 0; row < records.Count; row++)
            {
                var record = records[row];
                Times[row] = record.Time;
                Buckets[row] = HistoryTimeline.GetOffset(record.Time, records[0].Time, unit, 1);
                intervalValues[row] = new double[7];
                cumulativeValues[row] = new double[7];
                for (int metric = 0; metric < 7; metric++)
                {
                    double value = metric == 6 ? record.TotalMeters : metric >= 4 ? record.Values[metric] / 96 * 0.0254 : record.Values[metric];
                    intervalValues[row][metric] = value;
                    totals[metric] += value;
                    cumulativeValues[row][metric] = totals[metric];
                    intervalMax[metric] = Math.Max(intervalMax[metric], value);
                    cumulativeMax[metric] = totals[metric];
                }
            }
        }

        public double Value(int row, int metric, bool cumulative)
        {
            return (cumulative ? cumulativeValues : intervalValues)[row][metric];
        }
        public double Maximum(int metric, bool cumulative) { return (cumulative ? cumulativeMax : intervalMax)[metric]; }

        // Binary search restricts paint work to visible samples plus line endpoints.
        public void VisibleRange(double fromBucket, double toBucket, out int first, out int end)
        {
            int low = 0, high = Count;
            while (low < high) { int mid = low + (high - low) / 2; if (Buckets[mid] < fromBucket) low = mid + 1; else high = mid; }
            first = Math.Max(0, low - 1);
            high = Count;
            while (low < high) { int mid = low + (high - low) / 2; if (Buckets[mid] <= toBucket) low = mid + 1; else high = mid; }
            end = Math.Min(Count, low + 1);
        }
    }

    internal sealed class HistoryStore
    {
        private readonly string directory;
        public HistoryStore(string directory) { this.directory = directory; }

        private IEnumerable<string> DailyFiles()
        {
            foreach (string folder in new[] { directory, Path.Combine(directory, "Windows") })
            {
                if (!Directory.Exists(folder)) continue;
                foreach (string path in Directory.EnumerateFiles(folder, "*.csv"))
                {
                    DateTime date;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) yield return path;
                }
            }
        }

        public static bool MatchesTitles(string title, IEnumerable<string> patterns)
        {
            return patterns.Any(p => !string.IsNullOrWhiteSpace(p) &&
                (title ?? "").IndexOf(p.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public List<string> RecordedTitles()
        {
            var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in DailyFiles())
                foreach (string line in File.ReadLines(file))
                {
                    var cells = ParseCsv(line);
                    if (cells.Length == 9 && cells[0] != "Time" && !string.IsNullOrWhiteSpace(cells[8])) titles.Add(cells[8]);
                }
            return titles.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public int DeleteTitles(IEnumerable<string> titles)
        {
            var patterns = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
            if (patterns.Length == 0) return 0;
            int deleted = 0;
            foreach (string file in DailyFiles())
            {
                string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                int matches = 0;
                try
                {
                    using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(false)))
                        foreach (string line in File.ReadLines(file))
                        {
                            var cells = ParseCsv(line);
                            if (cells.Length == 9 && cells[0] != "Time" && MatchesTitles(cells[8], patterns)) matches++;
                            else writer.WriteLine(line);
                        }
                    // Replace each completed file atomically; unrelated and malformed rows are retained.
                    if (matches > 0) { File.Replace(temporary, file, null); deleted += matches; }
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return deleted;
        }

        public int NormalizeZeroRecords()
        {
            int deleted = 0;
            foreach (string file in DailyFiles())
            {
                string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                int matches = 0;
                try
                {
                    using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(false)))
                        foreach (string line in File.ReadLines(file))
                        {
                            HistoryRecord record;
                            if (TryReadRecord(line, out record) && record.Values.All(v => v == 0)) matches++;
                            else writer.WriteLine(line);
                        }
                    // Only replace a complete file. Keep headers, active records and unreadable rows.
                    if (matches > 0) { File.Replace(temporary, file, null); deleted += matches; }
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return deleted;
        }

        public int DeleteAll()
        {
            // Only recognized daily files belong to this feature. Never remove
            // settings, exported files, backups or unrelated nested directories.
            var files = new List<string>();
            foreach (string folder in new[] { directory, Path.Combine(directory, "Windows") })
            {
                if (!Directory.Exists(folder)) continue;
                foreach (string file in Directory.EnumerateFiles(folder, "*.csv"))
                {
                    DateTime date;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) files.Add(file);
                }
            }
            foreach (string file in files) File.Delete(file);
            return files.Count;
        }

        private const string CsvHeader = "Time,Keys,LeftClicks,RightClicks,Wheel,MousePixels,DragPixels,Application,WindowTitle";
        private const string LegacyCsvHeader = "Time,Keys,LeftClicks,RightClicks,Wheel,MousePixels,DragPixels";

        private static string CsvRecord(HistoryRecord record)
        {
            return record.Time.ToString("o", CultureInfo.InvariantCulture) + "," +
                string.Join(",", record.Values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "," +
                Escape(record.Application) + "," + Escape(record.WindowTitle);
        }

        private static bool TryReadRecord(string line, out HistoryRecord record)
        {
            record = new HistoryRecord();
            var cells = ParseCsv(line);
            if ((cells.Length != 7 && cells.Length != 9) || !DateTimeOffset.TryParseExact(cells[0], "o",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out record.Time)) return false;
            for (int i = 0; i < 6; i++)
                if (!double.TryParse(cells[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out record.Values[i]) ||
                    double.IsNaN(record.Values[i]) || double.IsInfinity(record.Values[i]) || record.Values[i] < 0) return false;
            if (cells.Length == 9) { record.Application = cells[7]; record.WindowTitle = cells[8]; }
            return true;
        }

        private List<HistoryRecord> ReadAllRecords(out int invalidRows)
        {
            var records = new List<HistoryRecord>();
            invalidRows = 0;
            foreach (string file in DailyFiles())
                foreach (string line in File.ReadLines(file))
                {
                    if (line == CsvHeader || line == LegacyCsvHeader) continue;
                    HistoryRecord record;
                    if (TryReadRecord(line, out record)) records.Add(record);
                    else invalidRows++;
                }
            return records.OrderBy(r => r.Time).ToList();
        }

        public int ExportCsv(string path, out int invalidRows)
        {
            string target = Path.GetFullPath(path);
            string storage = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (target.StartsWith(storage, StringComparison.OrdinalIgnoreCase))
                throw new IOException("自動保存用の履歴フォルダー以外を出力先に指定してください。");
            var records = ReadAllRecords(out invalidRows);
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true)))
                {
                    writer.WriteLine(CsvHeader);
                    foreach (var record in records) writer.WriteLine(CsvRecord(record));
                }
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return records.Count;
        }

        public int ImportCsv(string path, out int duplicates)
        {
            var incoming = new List<HistoryRecord>();
            // Validate the entire input before changing any history files.
            using (var reader = new StreamReader(path, new UTF8Encoding(false, true), true))
            {
                string header = reader.ReadLine();
                if (header != CsvHeader && header != LegacyCsvHeader)
                    throw new FormatException("履歴CSVの見出しが一致しません。履歴CSV出力で作成したファイルを指定してください。");
                string line;
                int number = 1;
                while ((line = reader.ReadLine()) != null)
                {
                    number++;
                    HistoryRecord record;
                    if (ParseCsv(line).Length != (header == CsvHeader ? 9 : 7) || !TryReadRecord(line, out record))
                        throw new FormatException(number + "行目の日時・数値・CSV形式が正しくありません。読み込みを中止しました。");
                    incoming.Add(record);
                }
            }
            int ignored;
            var existing = ReadAllRecords(out ignored).GroupBy(RecordKey).ToDictionary(g => g.Key, g => g.Count());
            var additions = new List<HistoryRecord>();
            duplicates = 0;
            foreach (var record in incoming)
            {
                string key = RecordKey(record);
                int count;
                if (existing.TryGetValue(key, out count) && count > 0) { existing[key] = count - 1; duplicates++; }
                else additions.Add(record);
            }
            if (additions.Count == 0) return 0;
            string folder = Path.Combine(directory, "Windows");
            Directory.CreateDirectory(folder);
            foreach (var day in additions.GroupBy(r => r.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            {
                string target = Path.Combine(folder, day.Key + ".csv");
                string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(false)))
                    {
                        if (File.Exists(target))
                            foreach (string line in File.ReadLines(target)) writer.WriteLine(line);
                        else writer.WriteLine(CsvHeader);
                        foreach (var record in day) writer.WriteLine(CsvRecord(record));
                    }
                    if (File.Exists(target)) File.Replace(temporary, target, null);
                    else File.Move(temporary, target);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return additions.Count;
        }

        private static string RecordKey(HistoryRecord record)
        {
            return record.Time.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture) + "," +
                string.Join(",", record.Values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "," +
                Escape(record.Application) + "," + Escape(record.WindowTitle);
        }

        public void Append(HistoryRecord record) { AppendBatch(new[] { record }); }

        public void AppendBatch(IList<HistoryRecord> records)
        {
            records = records.Where(r => r.Values.Any(v => v > 0)).ToList();
            if (records.Count == 0) return;
            string date = records[0].Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (records.Any(r => r.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != date))
                throw new ArgumentException("A batch must belong to one local date.");
            string folder = Path.Combine(directory, "Windows");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, date + ".csv");
            using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                long originalLength = stream.Length;
                stream.Seek(0, SeekOrigin.End);
                try
                {
                    var text = new StringBuilder();
                    if (originalLength == 0) text.AppendLine("Time,Keys,LeftClicks,RightClicks,Wheel,MousePixels,DragPixels,Application,WindowTitle");
                    foreach (var record in records)
                        text.AppendLine(record.Time.ToString("o", CultureInfo.InvariantCulture) + "," +
                            string.Join(",", record.Values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "," +
                            Escape(record.Application) + "," + Escape(record.WindowTitle));
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text.ToString());
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                catch { stream.SetLength(originalLength); throw; }
            }
        }

        private static string Escape(string text)
        {
            text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        private static string[] ParseCsv(string line)
        {
            var cells = new List<string>();
            var value = new StringBuilder();
            bool quoted = false, closed = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { value.Append('"'); i++; }
                        else { quoted = false; closed = true; }
                    }
                    else value.Append(ch);
                }
                else if (ch == ',') { cells.Add(value.ToString()); value.Clear(); closed = false; }
                else if (ch == '"' && value.Length == 0 && !closed) quoted = true;
                else if (closed || ch == '"') return new string[0];
                else value.Append(ch);
            }
            if (quoted) return new string[0];
            cells.Add(value.ToString());
            return cells.ToArray();
        }

        public static List<HistoryRecord> Filter(IEnumerable<HistoryRecord> records, string application, string title)
        {
            application = (application ?? "").Trim(); title = (title ?? "").Trim();
            return records.Where(r => (application.Length == 0 || r.Application.IndexOf(application, StringComparison.OrdinalIgnoreCase) >= 0) &&
                (title.Length == 0 || r.WindowTitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        }

        public List<HistoryRecord> Read(DateTimeOffset from, DateTimeOffset to, out int invalidRows)
        {
            var result = new List<HistoryRecord>();
            invalidRows = 0;
            if (!Directory.Exists(directory)) return result;
            var files = Directory.EnumerateFiles(directory, "*.csv");
            string windowsFolder = Path.Combine(directory, "Windows");
            if (Directory.Exists(windowsFolder)) files = files.Concat(Directory.EnumerateFiles(windowsFolder, "*.csv"));
            foreach (string file in files)
            {
                DateTime date;
                if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) continue;
                // Include adjacent dates for records written in other time zones.
                if (date < from.Date.AddDays(-1) || date > to.Date.AddDays(1)) continue;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.StartsWith("Time,")) continue;
                        var cells = ParseCsv(line);
                        var record = new HistoryRecord();
                        bool valid = (cells.Length == 7 || cells.Length == 9) && DateTimeOffset.TryParseExact(cells[0], "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out record.Time);
                        for (int i = 0; valid && i < 6; i++)
                            valid = double.TryParse(cells[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out record.Values[i]) &&
                                !double.IsNaN(record.Values[i]) && !double.IsInfinity(record.Values[i]) && record.Values[i] >= 0;
                        if (!valid) { invalidRows++; continue; }
                        if (cells.Length == 9) { record.Application = cells[7]; record.WindowTitle = cells[8]; }
                        if (record.Time >= from && record.Time <= to) result.Add(record);
                    }
                }
            }
            return result.OrderBy(r => r.Time).ToList();
        }

        // Fill chart-only buckets; the history table and persisted records stay sparse.
        public static List<HistoryRecord> FillChartGaps(IList<HistoryRecord> aggregated, TimeSpan unit,
            DateTimeOffset from, DateTimeOffset to)
        {
            if (unit.Ticks <= 0) throw new ArgumentOutOfRangeException("unit");
            long first = from.LocalDateTime.Ticks / unit.Ticks * unit.Ticks;
            long last = to.LocalDateTime.Ticks / unit.Ticks * unit.Ticks;
            var byTime = aggregated.ToDictionary(r => r.Time.LocalDateTime.Ticks);
            var filled = new List<HistoryRecord>();
            for (long time = first; time <= last; time += unit.Ticks)
            {
                HistoryRecord record;
                if (!byTime.TryGetValue(time, out record))
                    record = new HistoryRecord { Time = new DateTimeOffset(new DateTime(time, DateTimeKind.Local)) };
                filled.Add(record);
            }
            return filled;
        }

        public static List<HistoryRecord> Aggregate(IEnumerable<HistoryRecord> records, TimeSpan unit)
        {
            if (unit.Ticks <= 0) throw new ArgumentOutOfRangeException("unit");
            return records.GroupBy(r => r.Time.LocalDateTime.Ticks / unit.Ticks)
                .OrderBy(g => g.Key).Select(g => new HistoryRecord
                {
                    Time = new DateTimeOffset(new DateTime(g.Key * unit.Ticks, DateTimeKind.Local)),
                    Values = Enumerable.Range(0, 6).Select(i => g.Sum(r => r.Values[i])).ToArray()
                }).ToList();
        }
    }
}
