using System.Text;

namespace Sieve.UI
{
    public sealed partial class SieveDialog
    {
        // Assets/sieve.css; every page of Sieve uses it.
        private static readonly string PageStyles = Encoding.UTF8.GetString(ReadEmbeddedResource("Sieve.Styles.css"));

        // Drawn by Design/make-logo.mjs (Assets/sieve-logo-light.svg). The pixel that got through can move on its own.
        private const string MarkBlocks = "M0 0h9v1h-9zM0 1h9v1h-9zM0 2h2v1h-2zM0 3h2v1h-2zM0 4h2v1h-2zM3 4h2v1h-2zM6 4h3v1h-3zM7 5h2v1h-2zM7 6h2v1h-2zM0 7h9v1h-9zM0 8h9v1h-9z";
        private const string WordBlocks = "M0 0h9v1h-9zM0 1h9v1h-9zM0 2h2v1h-2zM10 2h2v1h-2zM13 2h5v1h-5zM19 2h2v1h-2zM23 2h2v1h-2zM26 2h5v1h-5zM0 3h2v1h-2zM10 3h2v1h-2zM13 3h2v1h-2zM19 3h2v1h-2zM23 3h2v1h-2zM26 3h2v1h-2zM0 4h2v1h-2zM3 4h2v1h-2zM6 4h3v1h-3zM10 4h2v1h-2zM13 4h2v1h-2zM19 4h2v1h-2zM23 4h2v1h-2zM26 4h2v1h-2zM7 5h2v1h-2zM10 5h2v1h-2zM13 5h4v1h-4zM19 5h2v1h-2zM23 5h2v1h-2zM26 5h4v1h-4zM7 6h2v1h-2zM10 6h2v1h-2zM13 6h2v1h-2zM19 6h2v1h-2zM23 6h2v1h-2zM26 6h2v1h-2zM0 7h9v1h-9zM10 7h2v1h-2zM13 7h2v1h-2zM20 7h4v1h-4zM26 7h2v1h-2zM0 8h9v1h-9zM10 8h2v1h-2zM13 8h5v1h-5zM21 8h2v1h-2zM26 8h5v1h-5z";
        private const string ChosenPixel = "<path class='chosen' fill='#FB50FD' d='M2 6h1v1h-1z'/>";

        private const string Mark = "<svg class='sieve-mark' viewBox='0 0 9 9' shape-rendering='crispEdges' aria-hidden='true'><path fill='currentColor' d='" + MarkBlocks + "'/>" + ChosenPixel + "</svg>";
        private const string Logo = "<svg class='sieve-logo' viewBox='0 0 31 9' shape-rendering='crispEdges' role='img' aria-label='Sieve'><path fill='currentColor' d='" + WordBlocks + "'/>" + ChosenPixel + "</svg>";
    }
}
