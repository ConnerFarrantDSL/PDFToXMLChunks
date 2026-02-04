using System.Text;
using System.Xml;

using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace PdfToXmlParser
{
    class Program
    {
        static void Main(string[] args)
        {
            // Hard-coded paths for debugging
            string inputPath = @"fileIn";
            string outputPath = @"fileOut";

            var parser = new PdfParser();
            parser.ParseToXml(inputPath, outputPath);
        }
    }

    public class PdfParser
    {
        public void ParseToXml(string inputPath, string outputPath)
        {
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = Encoding.UTF8
            };

            using (var document = PdfDocument.Open(inputPath))
            using (var writer = XmlWriter.Create(outputPath, settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("PDF");

                // Document metadata
                WriteDocumentInfo(writer, document);

                // Extract content as heading-based chunks
                WriteChunks(writer, document);

                writer.WriteEndElement(); // PDF
                writer.WriteEndDocument();
            }

            Console.WriteLine($"PDF parsed to XML with {CountChunks(outputPath)} chunks based on headings");
        }

        private void WriteDocumentInfo(XmlWriter writer, PdfDocument document)
        {
            writer.WriteStartElement("DocumentInfo");

            var info = document.Information;
            if (info != null)
            {
                WriteIfNotEmpty(writer, "Title", info.Title);
                WriteIfNotEmpty(writer, "Author", info.Author);
                WriteIfNotEmpty(writer, "Subject", info.Subject);
                WriteIfNotEmpty(writer, "Keywords", info.Keywords);
                WriteIfNotEmpty(writer, "Creator", info.Creator);
                WriteIfNotEmpty(writer, "Producer", info.Producer);

                if (info.CreationDate != null)
                    writer.WriteElementString("CreationDate", info.CreationDate);

                if (info.ModifiedDate != null)
                    writer.WriteElementString("ModifiedDate", info.ModifiedDate);
            }

            writer.WriteElementString("PageCount", document.NumberOfPages.ToString());
            writer.WriteElementString("Version", document.Version.ToString());

            writer.WriteEndElement(); // DocumentInfo
        }

        private void WriteChunks(XmlWriter writer, PdfDocument document)
        {
            writer.WriteStartElement("Chunks");

            var allBlocks = new List<TextBlock>();

            // First pass: collect all text blocks from all pages
            for (int i = 1; i <= document.NumberOfPages; i++)
            {
                var page = document.GetPage(i);
                var words = page.GetWords().ToList();
                var pageBlocks = DetectTextBlocks(page, words, i);
                allBlocks.AddRange(pageBlocks);
            }

            // Second pass: group by headings
            var chunks = GroupByHeadings(allBlocks);

            // Write chunks with context relationships
            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];

                writer.WriteStartElement("Chunk");
                writer.WriteAttributeString("id", $"chunk_{i}");
                writer.WriteAttributeString("type", chunk.Type);

                // Heading information
                if (!string.IsNullOrEmpty(chunk.Heading))
                {
                    writer.WriteAttributeString("heading", chunk.Heading);
                    writer.WriteAttributeString("headingLevel", chunk.HeadingLevel.ToString());
                }

                // Page range
                writer.WriteAttributeString("startPage", chunk.StartPage.ToString());
                writer.WriteAttributeString("endPage", chunk.EndPage.ToString());

                // Context relationships
                if (i > 0)
                    writer.WriteAttributeString("previousChunk", $"chunk_{i - 1}");
                if (i < chunks.Count - 1)
                    writer.WriteAttributeString("nextChunk", $"chunk_{i + 1}");

                // Parent/child relationships for nested headings
                if (chunk.ParentChunkIndex.HasValue)
                    writer.WriteAttributeString("parentChunk", $"chunk_{chunk.ParentChunkIndex.Value}");

                if (chunk.ChildChunkIndices.Any())
                {
                    var childRefs = string.Join(",", chunk.ChildChunkIndices.Select(idx => $"chunk_{idx}"));
                    writer.WriteAttributeString("childChunks", childRefs);
                }

                // Related chunks (same heading level, similar topic)
                if (chunk.RelatedChunkIndices.Any())
                {
                    var relatedRefs = string.Join(",", chunk.RelatedChunkIndices.Select(idx => $"chunk_{idx}"));
                    writer.WriteAttributeString("relatedChunks", relatedRefs);
                }

                // Content blocks
                writer.WriteStartElement("Content");
                foreach (var block in chunk.Blocks)
                {
                    writer.WriteStartElement("Block");
                    writer.WriteAttributeString("type", block.Type);
                    writer.WriteAttributeString("page", block.Page.ToString());

                    if (block.FontSize > 0)
                        writer.WriteAttributeString("fontSize", block.FontSize.ToString("F1"));

                    if (!string.IsNullOrEmpty(block.FontName))
                        writer.WriteAttributeString("font", block.FontName);

                    writer.WriteAttributeString("x", block.X.ToString("F2"));
                    writer.WriteAttributeString("y", block.Y.ToString("F2"));

                    writer.WriteString(block.Text);
                    writer.WriteEndElement(); // Block
                }
                writer.WriteEndElement(); // Content

                // Full text for this chunk (useful for embeddings)
                writer.WriteStartElement("FullText");
                var fullText = string.Join("\n", chunk.Blocks.Select(b => b.Text));
                writer.WriteCData(fullText);
                writer.WriteEndElement(); // FullText

                // Metadata for filtering/search
                writer.WriteStartElement("Metadata");
                writer.WriteElementString("WordCount", chunk.WordCount.ToString());
                writer.WriteElementString("CharCount", chunk.CharCount.ToString());
                writer.WriteElementString("BlockCount", chunk.Blocks.Count.ToString());

                // Extract key terms (simple word frequency)
                var keyTerms = ExtractKeyTerms(fullText, 5);
                if (keyTerms.Any())
                {
                    writer.WriteElementString("KeyTerms", string.Join(", ", keyTerms));
                }

                writer.WriteEndElement(); // Metadata

                writer.WriteEndElement(); // Chunk
            }

            writer.WriteEndElement(); // Chunks

            Console.WriteLine($"Created {chunks.Count} heading-based chunks");
        }

        private List<DocumentChunk> GroupByHeadings(List<TextBlock> blocks)
        {
            var chunks = new List<DocumentChunk>();
            var currentChunk = new DocumentChunk();
            var headingStack = new Stack<(int level, int chunkIndex)>();

            for (int i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];

                // Only create new chunks for structural headings, not admonitions
                if ((block.Type == "heading" || block.Type == "subheading" || block.Type == "title")
                    && !IsAdmonition(block.Text))
                {
                    // Save previous chunk if it has content
                    if (currentChunk.Blocks.Any())
                    {
                        FinalizeChunk(currentChunk);
                        chunks.Add(currentChunk);
                    }

                    // Start new chunk with this heading
                    currentChunk = new DocumentChunk
                    {
                        Type = "section",
                        Heading = block.Text,
                        HeadingLevel = DetermineHeadingLevel(block.Type, block.FontSize),
                        StartPage = block.Page,
                        EndPage = block.Page
                    };

                    currentChunk.Blocks.Add(block);

                    // Handle hierarchical relationships
                    var currentLevel = currentChunk.HeadingLevel;

                    // Pop stack until we find a parent (higher level = lower number)
                    while (headingStack.Any() && headingStack.Peek().level >= currentLevel)
                    {
                        headingStack.Pop();
                    }

                    // Set parent relationship
                    if (headingStack.Any())
                    {
                        var parentInfo = headingStack.Peek();
                        currentChunk.ParentChunkIndex = parentInfo.chunkIndex;

                        // Add this as child to parent
                        if (parentInfo.chunkIndex < chunks.Count)
                        {
                            chunks[parentInfo.chunkIndex].ChildChunkIndices.Add(chunks.Count);
                        }
                    }

                    // Push current heading onto stack
                    headingStack.Push((currentLevel, chunks.Count));
                }
                else
                {
                    // Add content block to current chunk (including admonitions, paragraphs, lists, etc.)
                    if (currentChunk.Blocks.Any())
                    {
                        currentChunk.Blocks.Add(block);
                        currentChunk.EndPage = Math.Max(currentChunk.EndPage, block.Page);
                    }
                    else
                    {
                        // Content before first heading - create an intro chunk
                        if (!chunks.Any() || chunks.Last().Heading != "[Introduction]")
                        {
                            if (currentChunk.Blocks.Any())
                            {
                                FinalizeChunk(currentChunk);
                                chunks.Add(currentChunk);
                            }

                            currentChunk = new DocumentChunk
                            {
                                Type = "introduction",
                                Heading = "[Introduction]",
                                HeadingLevel = 0,
                                StartPage = block.Page,
                                EndPage = block.Page
                            };
                        }
                        currentChunk.Blocks.Add(block);
                    }
                }
            }

            // Add final chunk
            if (currentChunk.Blocks.Any())
            {
                FinalizeChunk(currentChunk);
                chunks.Add(currentChunk);
            }

            // Merge very short chunks with their neighbors (fewer than 50 words)
            chunks = MergeShortChunks(chunks);

            // Third pass: identify related chunks (same level, similar keywords)
            IdentifyRelatedChunks(chunks);

            return chunks;
        }

        private List<DocumentChunk> MergeShortChunks(List<DocumentChunk> chunks)
        {
            var merged = new List<DocumentChunk>();

            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];

                // If this chunk is too short (< 50 words) and not the last chunk
                if (chunk.WordCount < 50 && i < chunks.Count - 1)
                {
                    var nextChunk = chunks[i + 1];

                    // Only merge if they're at the same or similar level
                    // Don't merge a parent with its child
                    if (Math.Abs(chunk.HeadingLevel - nextChunk.HeadingLevel) <= 1
                        && nextChunk.ParentChunkIndex != i)
                    {
                        // Merge into next chunk
                        Console.WriteLine($"Merging short chunk '{chunk.Heading}' ({chunk.WordCount} words) into '{nextChunk.Heading}'");

                        // Prepend current chunk's blocks to next chunk
                        nextChunk.Blocks.InsertRange(0, chunk.Blocks);
                        nextChunk.StartPage = Math.Min(chunk.StartPage, nextChunk.StartPage);
                        nextChunk.Heading = $"{chunk.Heading} / {nextChunk.Heading}";

                        // Recalculate word count
                        FinalizeChunk(nextChunk);

                        // Skip this chunk (it's been merged)
                        continue;
                    }
                }

                merged.Add(chunk);
            }

            return merged;
        }

        private void FinalizeChunk(DocumentChunk chunk)
        {
            var fullText = string.Join(" ", chunk.Blocks.Select(b => b.Text));
            chunk.WordCount = fullText.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
            chunk.CharCount = fullText.Length;
        }

        private int DetermineHeadingLevel(string type, double fontSize)
        {
            // Level 1: title (largest)
            // Level 2: heading
            // Level 3: subheading

            if (type == "title") return 1;
            if (type == "heading") return 2;
            if (type == "subheading") return 3;

            // Fallback based on font size
            if (fontSize > 16) return 1;
            if (fontSize > 14) return 2;
            return 3;
        }

        private void IdentifyRelatedChunks(List<DocumentChunk> chunks)
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                var chunkTerms = ExtractKeyTerms(
                    string.Join(" ", chunk.Blocks.Select(b => b.Text)),
                    10
                ).ToHashSet();

                for (int j = 0; j < chunks.Count; j++)
                {
                    if (i == j) continue;
                    if (Math.Abs(chunks[j].HeadingLevel - chunk.HeadingLevel) > 1) continue; // Only relate similar levels

                    var otherTerms = ExtractKeyTerms(
                        string.Join(" ", chunks[j].Blocks.Select(b => b.Text)),
                        10
                    ).ToHashSet();

                    // If they share significant terms, mark as related
                    var commonTerms = chunkTerms.Intersect(otherTerms).Count();
                    if (commonTerms >= 2) // At least 2 common key terms
                    {
                        chunk.RelatedChunkIndices.Add(j);
                    }
                }
            }
        }

        private List<string> ExtractKeyTerms(string text, int count)
        {
            if (string.IsNullOrWhiteSpace(text)) return new List<string>();

            // Simple word frequency (excluding common words)
            var stopWords = new HashSet<string>
            {
                "the", "a", "an", "and", "or", "but", "in", "on", "at", "to", "for",
                "of", "with", "by", "from", "as", "is", "was", "are", "were", "been",
                "be", "have", "has", "had", "do", "does", "did", "will", "would", "could",
                "should", "may", "might", "can", "this", "that", "these", "those", "it",
                "its", "they", "them", "their"
            };

            var words = text.ToLower()
                .Split(new[] { ' ', '\n', '\r', '\t', '.', ',', '!', '?', ';', ':', '"', '\'', '(', ')' },
                       StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length > 3 && !stopWords.Contains(w))
                .GroupBy(w => w)
                .OrderByDescending(g => g.Count())
                .Take(count)
                .Select(g => g.Key)
                .ToList();

            return words;
        }

        private List<TextBlock> DetectTextBlocks(Page page, List<Word> words, int pageNumber)
        {
            var blocks = new List<TextBlock>();
            if (!words.Any()) return blocks;

            // Calculate average font size
            var avgFontSize = words.Average(w => w.Letters.FirstOrDefault()?.FontSize ?? 0);
            var maxFontSize = words.Max(w => w.Letters.FirstOrDefault()?.FontSize ?? 0);

            // Group words into lines based on Y position
            var lines = GroupWordsIntoLines(words, page.Height);

            foreach (var line in lines)
            {
                var firstWord = line.First();
                var firstLetter = firstWord.Letters.FirstOrDefault();

                if (firstLetter == null) continue;

                var fontSize = firstLetter.FontSize;
                var fontName = firstLetter.FontName;
                var text = string.Join(" ", line.Select(w => w.Text));

                // Detect block type based on font size and characteristics
                string blockType = "paragraph";

                // Check for inline callouts/admonitions first (DANGER, CAUTION, NOTE, WARNING)
                if (IsAdmonition(text))
                {
                    blockType = "admonition";
                }
                // Check for page headers/footers (small font, contains "Page" keyword)
                else if (fontSize < avgFontSize * 0.9 && (text.Contains("Page ") || text.Contains("Copyright")))
                {
                    blockType = "page-header";
                }
                // Check for numbered section headings (e.g., "13. Commissioning", "3.2.1 Setup")
                // Must be larger than average and pass the numbered heading test
                else if (IsNumberedHeading(text) && fontSize >= avgFontSize * 1.3)
                {
                    blockType = "heading";
                }
                // Large font size and reasonable length suggests heading
                else if (fontSize > avgFontSize * 1.5 && text.Length > 5 && text.Length < 200)
                {
                    blockType = "heading";
                }
                // Medium font size with good length
                else if (fontSize > avgFontSize * 1.2 && text.Length > 10 && text.Length < 150 && !text.StartsWith("1.") && !text.StartsWith("2."))
                {
                    blockType = "subheading";
                }
                // Short text with slightly larger font (but not too short - avoids single words)
                else if (text.Length >= 15 && text.Length < 80 && fontSize > avgFontSize * 1.15)
                {
                    blockType = "title";
                }
                // Procedural steps (numbered 1., 2., 3., etc.) or bullet points
                else if (IsBulletPoint(text) || IsProceduralStep(text))
                {
                    blockType = "list-item";
                }
                else if (IsTableLike(line))
                {
                    blockType = "table-row";
                }

                blocks.Add(new TextBlock
                {
                    Type = blockType,
                    Text = text,
                    FontSize = fontSize,
                    FontName = fontName,
                    X = firstWord.BoundingBox.Left,
                    Y = page.Height - firstWord.BoundingBox.Bottom, // Convert to top-down
                    Page = pageNumber
                });
            }

            return blocks;
        }

        private bool IsProceduralStep(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            var trimmed = text.Trim();

            // Single digit followed by period or parenthesis: "1.", "2)", "3."
            if (trimmed.Length >= 2 && char.IsDigit(trimmed[0]))
            {
                // Check if it's a single or double digit number
                int digitCount = 0;
                for (int i = 0; i < trimmed.Length && char.IsDigit(trimmed[i]); i++)
                {
                    digitCount++;
                }

                // Single or double digit (1-99) followed by . or ) is a step
                if (digitCount <= 2 && digitCount < trimmed.Length)
                {
                    var afterDigits = trimmed[digitCount];
                    if (afterDigits == '.' || afterDigits == ')')
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsAdmonition(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            var trimmed = text.Trim().ToUpper();

            // Single-word admonitions or very short callouts
            var admonitionKeywords = new[]
            {
                "CAUTION", "DANGER", "WARNING", "NOTE", "IMPORTANT",
                "TIP", "NOTICE", "ATTENTION", "INFO", "SAFETY"
            };

            // If the entire text is just one of these keywords (or with minor punctuation)
            var cleanText = new string(trimmed.Where(c => char.IsLetter(c)).ToArray());

            if (admonitionKeywords.Contains(cleanText))
                return true;

            // Also catch things like "DANGER:" or "CAUTION -" (under 20 chars total)
            if (trimmed.Length < 20 && admonitionKeywords.Any(kw => trimmed.StartsWith(kw)))
                return true;

            return false;
        }

        private bool IsNumberedHeading(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            var trimmed = text.Trim();

            // Pattern: starts with number(s), optionally with dots (e.g., "13.", "3.2.1", "5.1")
            // followed by text (the actual heading)
            // Examples: "13. Commissioning", "3.2.1. Initial Setup", "14.2 Overview"

            if (trimmed.Length < 3) return false;

            var firstChar = trimmed[0];
            if (!char.IsDigit(firstChar)) return false;

            // Find where the number sequence ends
            int i = 0;
            int dotCount = 0;
            while (i < trimmed.Length && (char.IsDigit(trimmed[i]) || trimmed[i] == '.'))
            {
                if (trimmed[i] == '.') dotCount++;
                i++;
            }

            // Extract the number part
            var numberPart = trimmed.Substring(0, i).TrimEnd('.');

            // Single-digit numbers (1, 2, 3) are likely procedural steps, NOT section headings
            // Exception: if it has multiple levels (e.g., "1.2", "2.3.1"), it's a section heading
            if (numberPart.Length <= 2 && !numberPart.Contains('.'))
            {
                // This is like "1." or "2." - likely a procedural step
                return false;
            }

            // Multi-level numbering (e.g., "14.2.1", "3.2") suggests structural heading
            if (dotCount >= 2 || (dotCount == 1 && numberPart.Length > 2))
            {
                // After the number, there should be a space or punctuation, then meaningful text
                var afterNumber = trimmed.Substring(i).TrimStart();

                // Should have actual heading text (at least 3 chars, not all punctuation)
                if (afterNumber.Length >= 3 && afterNumber.Any(char.IsLetter))
                {
                    return true;
                }
            }

            return false;
        }

        private List<List<Word>> GroupWordsIntoLines(List<Word> words, double pageHeight)
        {
            var lines = new List<List<Word>>();
            if (!words.Any()) return lines;

            // Sort by Y position (top to bottom) then X position (left to right)
            var sortedWords = words.OrderByDescending(w => w.BoundingBox.Bottom)
                                   .ThenBy(w => w.BoundingBox.Left)
                                   .ToList();

            var currentLine = new List<Word> { sortedWords[0] };
            var currentY = sortedWords[0].BoundingBox.Bottom;
            var tolerance = sortedWords[0].BoundingBox.Height * 0.3; // 30% tolerance for same line

            for (int i = 1; i < sortedWords.Count; i++)
            {
                var word = sortedWords[i];

                // Check if word is on the same line (similar Y position)
                if (Math.Abs(word.BoundingBox.Bottom - currentY) <= tolerance)
                {
                    currentLine.Add(word);
                }
                else
                {
                    // New line
                    lines.Add(currentLine.OrderBy(w => w.BoundingBox.Left).ToList());
                    currentLine = new List<Word> { word };
                    currentY = word.BoundingBox.Bottom;
                    tolerance = word.BoundingBox.Height * 0.3;
                }
            }

            // Add the last line
            if (currentLine.Any())
            {
                lines.Add(currentLine.OrderBy(w => w.BoundingBox.Left).ToList());
            }

            return lines;
        }

        private bool IsBulletPoint(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            var trimmed = text.TrimStart();
            return trimmed.StartsWith("•") ||
                   trimmed.StartsWith("·") ||
                   trimmed.StartsWith("-") ||
                   trimmed.StartsWith("*") ||
                   (trimmed.Length > 2 && char.IsDigit(trimmed[0]) &&
                    (trimmed[1] == '.' || trimmed[1] == ')'));
        }

        private bool IsTableLike(List<Word> line)
        {
            // Simple heuristic: if words are spread out evenly, might be table
            if (line.Count < 2) return false;

            var positions = line.Select(w => w.BoundingBox.Left).OrderBy(x => x).ToList();
            var gaps = new List<double>();

            for (int i = 1; i < positions.Count; i++)
            {
                gaps.Add(positions[i] - positions[i - 1]);
            }

            // If gaps are relatively consistent and large, likely a table
            if (gaps.Any())
            {
                var avgGap = gaps.Average();
                return avgGap > 50 && gaps.All(g => Math.Abs(g - avgGap) < avgGap * 0.5);
            }

            return false;
        }

        private void WriteIfNotEmpty(XmlWriter writer, string elementName, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                writer.WriteElementString(elementName, value);
            }
        }

        private int CountChunks(string xmlPath)
        {
            try
            {
                var doc = new System.Xml.XmlDocument();
                doc.Load(xmlPath);
                return doc.SelectNodes("//Chunk")?.Count ?? 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    public class TextBlock
    {
        public string Type { get; set; }
        public string Text { get; set; }
        public double FontSize { get; set; }
        public string FontName { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public int Page { get; set; }
    }

    public class DocumentChunk
    {
        public string Type { get; set; }
        public string Heading { get; set; }
        public int HeadingLevel { get; set; }
        public int StartPage { get; set; }
        public int EndPage { get; set; }
        public List<TextBlock> Blocks { get; set; } = new List<TextBlock>();
        public int WordCount { get; set; }
        public int CharCount { get; set; }

        // Context relationships
        public int? ParentChunkIndex { get; set; }
        public List<int> ChildChunkIndices { get; set; } = new List<int>();
        public List<int> RelatedChunkIndices { get; set; } = new List<int>();
    }
}