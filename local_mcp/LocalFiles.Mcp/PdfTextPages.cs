using System.Collections.Generic;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// The text of a page, the same as PdfPig's Page.Text, without its lines, shapes and pictures. PdfPig's own Page keeps
    /// an object for every line: one dense CAD page needs over 1 GB, but the sandbox allows 512 MB.
    /// Use: doc.AddPageFactory&lt;PdfTextPage, PdfTextPageFactory&gt;(); doc.GetPage&lt;PdfTextPage&gt;(n).
    /// </summary>
    internal sealed class PdfTextPage
    {
        public string Text { get; set; }
    }

    internal sealed class PdfTextPageFactory : BasePageFactory<PdfTextPage>
    {
        // PdfPig looks for exactly this constructor.
        public PdfTextPageFactory(IPdfTokenScanner pdfScanner, IResourceStore resourceStore, ILookupFilterProvider filterProvider,
            IPageContentParser pageContentParser, ParsingOptions parsingOptions)
            : base(pdfScanner, resourceStore, filterProvider, pageContentParser, parsingOptions) { }

        protected override PdfTextPage ProcessPage(int pageNumber, DictionaryToken dictionary, NamedDestinations namedDestinations,
            MediaBox mediaBox, CropBox cropBox, UserSpaceUnit userSpaceUnit, PageRotationDegrees rotation,
            TransformationMatrix initialMatrix, IReadOnlyList<IGraphicsStateOperation> operations)
            => new PdfTextProcessor(pageNumber, ResourceStore, PdfScanner, PageContentParser, FilterProvider, cropBox, userSpaceUnit,
                rotation, initialMatrix, ParsingOptions).Process(pageNumber, operations);
    }

    internal sealed class PdfTextProcessor : BaseStreamProcessor<PdfTextPage>
    {
        private readonly StringBuilder _text = new StringBuilder();

        public PdfTextProcessor(int pageNumber, IResourceStore resourceStore, IPdfTokenScanner pdfScanner, IPageContentParser pageContentParser,
            ILookupFilterProvider filterProvider, CropBox cropBox, UserSpaceUnit userSpaceUnit, PageRotationDegrees rotation,
            TransformationMatrix initialMatrix, ParsingOptions parsingOptions)
            : base(pageNumber, resourceStore, pdfScanner, pageContentParser, filterProvider, cropBox, userSpaceUnit, rotation, initialMatrix, parsingOptions) { }

        public override PdfTextPage Process(int pageNumberCurrent, IReadOnlyList<IGraphicsStateOperation> operations)
        {
            PageNumber = pageNumberCurrent;
            CloneAllStates();
            ProcessOperations(operations);
            return new PdfTextPage { Text = _text.ToString() };
        }

        public override void RenderGlyph(IFont font, CurrentGraphicsState currentState, double fontSize, double pointSize, int code, string unicode,
            long currentOffset, in TransformationMatrix renderingMatrix, in TransformationMatrix textMatrix,
            in TransformationMatrix transformationMatrix, CharacterBoundingBox characterBoundingBox)
        {
            // An accent drawn after its letter belongs to that letter (as in PdfPig's Page.Text).
            if (unicode != null && unicode.Length == 1 && unicode[0] >= '\u0300' && unicode[0] <= '\u036F' && _text.Length > 0 && !char.IsSurrogate(_text[_text.Length - 1]))
            {
                string joined = (_text[_text.Length - 1] + unicode).Normalize(NormalizationForm.FormC);
                if (joined.Length == 1) { _text[_text.Length - 1] = joined[0]; return; }
            }
            _text.Append(unicode);
        }

        protected override void RenderXObjectImage(XObjectContentRecord xObjectContentRecord) { }
        protected override void RenderInlineImage(InlineImage inlineImage) { }
        public override void BeginSubpath() { }
        public override PdfPoint? CloseSubpath() => null;
        public override void StrokePath(bool close) { }
        public override void FillPath(FillingRule fillingRule, bool close) { }
        public override void FillStrokePath(FillingRule fillingRule, bool close) { }
        public override void MoveTo(double x, double y) { }
        public override void BezierCurveTo(double x2, double y2, double x3, double y3) { }
        public override void BezierCurveTo(double x1, double y1, double x2, double y2, double x3, double y3) { }
        public override void LineTo(double x, double y) { }
        public override void Rectangle(double x, double y, double width, double height) { }
        public override void EndPath() { }
        public override void ClosePath() { }
        public override void ModifyClippingIntersect(FillingRule clippingRule) { }
        protected override void ClipToRectangle(PdfRectangle rectangle, FillingRule clippingRule) { }
        public override void BeginMarkedContent(NameToken name, NameToken propertyDictionaryName, DictionaryToken properties) { }
        public override void EndMarkedContent() { }
        public override void PaintShading(NameToken shadingName) { }
    }
}
