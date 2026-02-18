using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace WordCounter;

internal static partial class Program
{
    [GeneratedRegex(@"[\p{L}\p{Nd}]+(?:[&@._:+/'-`]+[\p{L}\p{Nd}]+)*", RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    private const int ReaderBufferSize = 1024 * 1024;

    public static int Main(string[] args)
    {
        PrintAppHeader();

        if (args.Length != 3)
        {
            Console.Error.WriteLine("Missing required arguments: <directoryPath> <minWordLength> <processorCount>");
            return 1;
        }

        var directoryPath = args[0];

        if (!int.TryParse(args[1], out var minWordLength) || minWordLength < 0)
        {
            Console.Error.WriteLine("minWordLength must be a non-negative integer");
            return 1;
        }

        if (!int.TryParse(args[2], out var processorCount) || processorCount < 1)
        {
            Console.Error.WriteLine("processorCount must be a greater than one");
            return 1;
        }

        if (!Directory.Exists(directoryPath))
        {
            Console.Error.WriteLine($"Directory does not exist: {directoryPath}");
            return 1;
        }

        var stopwatch = Stopwatch.StartNew();
        var globalCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var partialResults = new ConcurrentBag<LocalWordCounter>();

        var files = Directory.EnumerateFiles(directoryPath, "*.txt", SearchOption.AllDirectories);

        try
        {
            Parallel.ForEach(
                Partitioner.Create(files, EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = processorCount
                },
                () => new LocalWordCounter(minWordLength),
                (filePath, _, localCounter) =>
                {
                    ProcessFile(filePath, localCounter);
                    return localCounter;
                },
                localCounter =>
                {
                    partialResults.Add(localCounter);
                });
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"Access denied:\n{ex}");
            return 1;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"I/O error:\n{ex}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error:\n{ex}");
            return 1;
        }

        foreach (var localCounter in partialResults)
        {
            localCounter.MergeInto(globalCounts);
        }

        stopwatch.Stop();

        var top = GetTop(globalCounts, 10);

        for (var i = top.Count - 1; i >= 0; i--)
        {
            var item = top[i];
            Console.WriteLine($"{top.Count - i}. {item.Word} : {item.Count}");
        }

        Console.WriteLine();
        Console.WriteLine($"Elapsed: {stopwatch.Elapsed.TotalSeconds:F3} s");

        return 0;
    }

    private static void PrintAppHeader()
    {
        Console.WriteLine("WordCounter - Parallel word frequency analyzer");
        Console.WriteLine("Finds top 10 most frequent words across text files in a directory.");
        Console.WriteLine("Words are extracted via regex; processing is multi-threaded.");
        Console.WriteLine("Usage:");
        Console.WriteLine("  WordCounter <directoryPath> <minWordLength> <processorCount>");
        Console.WriteLine("Arguments:");
        Console.WriteLine("  <directoryPath>   Path to folder with .txt files.");
        Console.WriteLine("  <minWordLength>   Count words with length greater than this value.");
        Console.WriteLine("  <processorCount>  Number of worker threads.");
        Console.WriteLine();
    }

    private static void ProcessFile(string filePath, LocalWordCounter localCounter)
    {
        using (var stream = new FileStream(filePath, new FileStreamOptions { BufferSize = ReaderBufferSize, Options = FileOptions.SequentialScan }))
        using (var reader = new StreamReader(stream, bufferSize: ReaderBufferSize))
        {
            var rentedBuffer = ArrayPool<char>.Shared.Rent(ReaderBufferSize);
            var tail = new StringBuilder(capacity: 32);

            try
            {
                while (true)
                {
                    var charsCount = reader.ReadBlock(rentedBuffer, 0, ReaderBufferSize);
                    if (charsCount == 0)
                    {
                        break;
                    }

                    var partition = rentedBuffer.AsSpan(0, charsCount);
                    var splitIndex = FindStableSplitIndex(partition);
                    var stablePart = partition[..splitIndex];
                    var tailPart = partition[splitIndex..];

                    if (stablePart.Length > 0)
                    {
                        if (tail.Length == 0)
                        {
                            CountWords(stablePart, localCounter);
                        }
                        else
                        {
                            tail.Append(stablePart);
                            CountWords(tail.ToString().AsSpan(), localCounter);
                            tail.Clear();
                        }
                    }

                    if (tailPart.Length > 0)
                    {
                        tail.Append(tailPart);
                    }
                }

                if (tail.Length > 0)
                {
                    CountWords(tail.ToString().AsSpan(), localCounter);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rentedBuffer);
            }
        }
    }

    private static int FindStableSplitIndex(ReadOnlySpan<char> source)
    {
        if (source.Length == 0)
        {
            return source.Length;
        }

        for (var i = source.Length - 1; i >= 0; i--)
        {
            if (!IsWordChar(source[i]))
            {
                return i + 1;
            }
        }

        return 0;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '&' or '@' or '.' or '_' or ':' or '+' or '/' or '\'' or '-';

    private static void CountWords(ReadOnlySpan<char> text, LocalWordCounter localCounter)
    {
        if (text.IsEmpty)
        {
            return;
        }

        foreach (var match in WordRegex().EnumerateMatches(text))
        {
            if (match.Length <= localCounter.MinWordLength)
            {
                continue;
            }

            localCounter.Add(text.Slice(match.Index, match.Length));
        }
    }

    private static List<(string Word, long Count)> GetTop(Dictionary<string, long> candidates, int topSize)
    {
        var heap = new PriorityQueue<string, long>();

        foreach (var (candidateWord, candidateCount) in candidates)
        {
            if (heap.Count < topSize)
            {
                heap.Enqueue(candidateWord, candidateCount);
                continue;
            }

            heap.TryPeek(out _, out var minCount);

            if (candidateCount > minCount)
            {
                heap.Dequeue();
                heap.Enqueue(candidateWord, candidateCount);
            }
        }

        var list = new List<(string Word, long Count)>(heap.Count);
        while (heap.TryDequeue(out var word, out var count))
        {
            list.Add((word, count));
        }

        return list;
    }

    private sealed class LocalWordCounter(int minWordLength)
    {
        private readonly Dictionary<string, long> _counts = new(StringComparer.OrdinalIgnoreCase);

        public int MinWordLength { get; } = minWordLength;

        public void Add(ReadOnlySpan<char> word)
        {
            var key = word.ToString(); // строка на каждый match
            if (_counts.TryGetValue(key, out var count))
            {
                _counts[key] = count + 1;
            }
            else
            {
                _counts[key] = 1;
            }
        }

        public void MergeInto(Dictionary<string, long> target)
        {
            foreach (var (word, count) in _counts)
            {
                if (target.TryGetValue(word, out _))
                {
                    target[word] += count;
                }
                else
                {
                    target[word] = count;
                }
            }
        }
    }
}
