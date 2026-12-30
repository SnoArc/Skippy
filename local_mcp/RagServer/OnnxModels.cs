using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace RagServer
{
    /// <summary>
    /// Runs intfloat/multilingual-e5-small (384-dim L2-normalized embeddings) and
    /// hotchpotch/japanese-reranker-xsmall-v2 (calibrated relevance probabilities 0..1)
    /// directly via native ONNX Runtime (CPU), with zero Python or PyTorch overhead.
    /// </summary>
    internal sealed class OnnxRagModels : IDisposable
    {
        public const int EmbeddingDim = 384;
        public const int MaxLength = 512;

        private readonly UnigramTokenizer _e5Tok;
        private readonly InferenceSession _e5Sess;
        private readonly bool _e5HasTokenTypeIds;
        private readonly UnigramTokenizer _rrTok;
        private readonly InferenceSession _rrSess;
        private readonly bool _rrHasTokenTypeIds;

        public OnnxRagModels(string modelsDir)
        {
            string e5Dir = Path.Combine(modelsDir, "multilingual-e5-small");
            string rrDir = Path.Combine(modelsDir, "japanese-reranker-xsmall-v2");
            string e5Model = Path.Combine(e5Dir, "model.onnx");
            string e5TokJson = Path.Combine(e5Dir, "tokenizer.json");
            string rrModel = Path.Combine(rrDir, "model.onnx");
            string rrTokJson = Path.Combine(rrDir, "tokenizer.json");

            if (!File.Exists(e5Model) || !File.Exists(e5TokJson))
                throw new FileNotFoundException($"Missing multilingual-e5-small ONNX files in '{e5Dir}'.");
            if (!File.Exists(rrModel) || !File.Exists(rrTokJson))
                throw new FileNotFoundException($"Missing japanese-reranker-xsmall-v2 ONNX files in '{rrDir}'.");

            using var opts = new SessionOptions();
            opts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            opts.IntraOpNumThreads = threads;
            opts.InterOpNumThreads = 1;
            opts.EnableMemoryPattern = true;

            _e5Tok = UnigramTokenizer.LoadFromTokenizerJson(e5TokJson);
            _e5Sess = new InferenceSession(e5Model, opts);
            _e5HasTokenTypeIds = _e5Sess.InputMetadata.ContainsKey("token_type_ids");

            try
            {
                _rrTok = UnigramTokenizer.LoadFromTokenizerJson(rrTokJson);
                _rrSess = new InferenceSession(rrModel, opts);
            }
            catch { _e5Sess.Dispose(); throw; }
            _rrHasTokenTypeIds = _rrSess.InputMetadata.ContainsKey("token_type_ids");

            // Release temporary JSON / build-trie objects from tokenizer load immediately
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        internal long[] TokenizeE5(string text) => _e5Tok.EncodeSingle(text, MaxLength);
        internal long[] TokenizeRerank(string query, string doc) => _rrTok.EncodePair(query, doc, MaxLength);

        /// <summary>Computes L2-normalized 384-dim embeddings (batching up to 16 sequences per ORT call).</summary>
        public float[][] EmbedBatch(IReadOnlyList<string> texts, int batchSize = 16)
        {
            var results = new float[texts.Count][];
            if (texts.Count == 0) return results;

            for (int start = 0; start < texts.Count; start += batchSize)
            {
                int count = Math.Min(batchSize, texts.Count - start);
                var seqs = new long[count][];
                int maxLen = 1;
                for (int i = 0; i < count; i++)
                {
                    seqs[i] = _e5Tok.EncodeSingle(texts[start + i], MaxLength);
                    if (seqs[i].Length > maxLen) maxLen = seqs[i].Length;
                }

                var inputIds = new long[count * maxLen];
                var attnMask = new long[count * maxLen];
                var tokenTypes = _e5HasTokenTypeIds ? new long[count * maxLen] : null;
                long padId = _e5Tok.PadId;

                for (int i = 0; i < count; i++)
                {
                    var s = seqs[i];
                    int rowOff = i * maxLen;
                    for (int j = 0; j < s.Length; j++)
                    {
                        inputIds[rowOff + j] = s[j];
                        attnMask[rowOff + j] = 1;
                    }
                    for (int j = s.Length; j < maxLen; j++)
                    {
                        inputIds[rowOff + j] = padId;
                        attnMask[rowOff + j] = 0;
                    }
                }

                var dims = new[] { count, maxLen };
                var inputs = new List<NamedOnnxValue>(3)
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, dims)),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attnMask, dims)),
                };
                if (_e5HasTokenTypeIds)
                    inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypes, dims)));

                using (var outputs = _e5Sess.Run(inputs))
                {
                    var hidden = outputs.First().AsTensor<float>();
                    int dim = hidden.Dimensions[2];
                    for (int i = 0; i < count; i++)
                    {
                        int seqLen = seqs[i].Length;
                        var vec = new float[dim];
                        double invLen = seqLen > 0 ? 1.0 / seqLen : 0.0;
                        for (int j = 0; j < seqLen; j++)
                            for (int d = 0; d < dim; d++)
                                vec[d] += hidden[i, j, d];

                        double normSq = 0.0;
                        for (int d = 0; d < dim; d++)
                        {
                            double v = vec[d] * invLen;
                            vec[d] = (float)v;
                            normSq += v * v;
                        }
                        float invNorm = normSq > 1e-24 ? (float)(1.0 / Math.Sqrt(normSq)) : 0f;
                        for (int d = 0; d < dim; d++) vec[d] *= invNorm;
                        results[start + i] = vec;
                    }
                }
            }
            return results;
        }

        public float[] EmbedOne(string text) => EmbedBatch(new[] { text }, 1)[0];

        /// <summary>Scores (query, document) pairs with japanese-reranker-xsmall-v2, returning sigmoid probabilities in [0, 1].</summary>
        public float[] RerankBatch(string query, IReadOnlyList<string> docs, int batchSize = 8)
        {
            var scores = new float[docs.Count];
            if (docs.Count == 0) return scores;

            for (int start = 0; start < docs.Count; start += batchSize)
            {
                int count = Math.Min(batchSize, docs.Count - start);
                var seqs = new long[count][];
                int maxLen = 1;
                for (int i = 0; i < count; i++)
                {
                    seqs[i] = _rrTok.EncodePair(query, docs[start + i], MaxLength);
                    if (seqs[i].Length > maxLen) maxLen = seqs[i].Length;
                }

                var inputIds = new long[count * maxLen];
                var attnMask = new long[count * maxLen];
                var tokenTypes = _rrHasTokenTypeIds ? new long[count * maxLen] : null;
                long padId = _rrTok.PadId;

                for (int i = 0; i < count; i++)
                {
                    var s = seqs[i];
                    int rowOff = i * maxLen;
                    for (int j = 0; j < s.Length; j++)
                    {
                        inputIds[rowOff + j] = s[j];
                        attnMask[rowOff + j] = 1;
                    }
                    for (int j = s.Length; j < maxLen; j++)
                    {
                        inputIds[rowOff + j] = padId;
                        attnMask[rowOff + j] = 0;
                    }
                }

                var dims = new[] { count, maxLen };
                var inputs = new List<NamedOnnxValue>(3)
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, dims)),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attnMask, dims)),
                };
                if (_rrHasTokenTypeIds)
                    inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypes, dims)));

                using (var outputs = _rrSess.Run(inputs))
                {
                    var logits = outputs.First().AsTensor<float>();
                    for (int i = 0; i < count; i++)
                    {
                        double logit = logits.Dimensions.Length == 2 ? logits[i, 0] : logits[i];
                        scores[start + i] = (float)(1.0 / (1.0 + Math.Exp(-logit)));
                    }
                }
            }
            return scores;
        }

        public void Dispose()
        {
            _e5Sess?.Dispose();
            _rrSess?.Dispose();
        }
    }
}
