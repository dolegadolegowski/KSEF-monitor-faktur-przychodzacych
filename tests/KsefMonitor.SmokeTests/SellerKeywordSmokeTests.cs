using System;

namespace KsefMonitor;

// Słowa kluczowe kategorii kosztów: odmiana nazw firm (dopełniacz) oraz
// firmy sprzątające i DDD, które nie mogą trafiać do materiałów medycznych.
internal static class SellerKeywordSmokeTests
{
    public static void Run(Action<bool, string> require)
    {
        var classifier = new SellerClassifier(null, []);
        string Category(string name) => classifier.Classify(new StoredInvoice { SellerName = name }).Category;

        require(Category("Ośrodek Medycyny Pracy Sp. z o.o.") == CostCategory.Services &&
                Category("Medycyna Pracy Jan Kos") == CostCategory.Services &&
                Category("Firma Utrzymania Czystości XYZ") == CostCategory.Services &&
                Category("Utrzymanie Czystości Blask s.c.") == CostCategory.Services,
            "Odmienione nazwy usług (medycyna pracy, utrzymanie czystości) nie trafiają do usług zewnętrznych.");
        require(Category("Usługi Sprzątające i Dezynfekcyjne Sp. z o.o.") == CostCategory.Services &&
                Category("Usługi Dezynsekcji, Deratyzacji i Dezynfekcji") == CostCategory.Services &&
                Category("Dezynfekcja Pro s.c.") == CostCategory.Services &&
                Category("Usługi Dezynfekcyjne Jan Kos") == CostCategory.Services,
            "Firma sprzątająca lub DDD trafia do materiałów medycznych zamiast do usług zewnętrznych.");
        require(Category("Środki Dezynfekcyjne Hurt Sp. z o.o.") == CostCategory.Medical &&
                Category("Preparaty Dezynfekcyjne Medisept") == CostCategory.Medical &&
                Category("Hurtownia Środków Dezynfekcyjnych Sp. z o.o.") == CostCategory.Medical &&
                Category("Artykuły Dezynfekcyjne XYZ") == CostCategory.Medical &&
                Category("Preparatów Dezynfekcyjnych Hurt") == CostCategory.Medical,
            "Dostawca środków dezynfekcyjnych nie trafia do materiałów medycznych.");
    }
}
