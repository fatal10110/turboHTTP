using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// The resume validator reads Last-Modified and Date with the shared HTTP-date parser (#460): the two obsolete
    /// RFC 9110 Section 5.6.7 formats are accepted, and the validator sent as If-Range is always an IMF-fixdate.
    /// </summary>
    public class FileDownloaderHttpDateTests
    {
        private const string LastModifiedImf = "Sun, 06 Nov 1994 08:49:37 GMT";

        [TestCase("Monday, 07-Nov-94 08:49:37 GMT")]
        [TestCase("Mon Nov  7 08:49:37 1994")]
        public void SelectStrongValidator_ObsoleteDate_IsAccepted(string date)
        {
            var headers = new HttpHeaders();
            headers.Set("Last-Modified", LastModifiedImf);
            headers.Set("Date", date);

            Assert.AreEqual(LastModifiedImf, FileDownloader.SelectStrongValidator(headers));
        }

        [TestCase("Sunday, 06-Nov-94 08:49:37 GMT")]
        [TestCase("Sun Nov  6 08:49:37 1994")]
        public void SelectStrongValidator_ObsoleteLastModified_IsSentAsImfFixdate(string lastModified)
        {
            var headers = new HttpHeaders();
            headers.Set("Last-Modified", lastModified);
            headers.Set("Date", "Mon, 07 Nov 1994 08:49:37 GMT");

            Assert.AreEqual(LastModifiedImf, FileDownloader.SelectStrongValidator(headers));
        }

        [TestCase("1994-11-06T08:49:37Z")]
        [TestCase("Sun, 06 Nov 1994 08:49:37 UTC")]
        public void SelectStrongValidator_NonHttpDateLastModified_IsNotAValidator(string lastModified)
        {
            var headers = new HttpHeaders();
            headers.Set("Last-Modified", lastModified);
            headers.Set("Date", "Mon, 07 Nov 1994 08:49:37 GMT");

            Assert.IsNull(FileDownloader.SelectStrongValidator(headers));
        }
    }
}
