# Historia zmian

## 0.9.1

- Raporty rozpoznają usługi zewnętrzne (biuro rachunkowe, kancelaria, utylizacja odpadów, sprzątanie, kurierzy, informatyka i inne), które wcześniej trafiały do pozostałych kosztów.
- Hurtownie i dostawcy materiałów medycznych, opatrunków oraz środków dezynfekcyjnych trafiają do kategorii `Materiały medyczne`.
- Obrót MyDR w nagłówku, podziale na lekarzy i powiadomieniach jest zawsze w polskim formacie kwot (`24 310,00 PLN`), niezależnie od ustawień regionalnych Windows.
- Znacznie mniej zapytań do API MyDR (bezpłatny pakiet: mniej niż 5000 miesięcznie): przy ok. 550 wizytach miesięcznie zużycie spada z ok. 6 500–9 000 do ok. 900–1 300 zapytań.
- Codzienna i ręczna synchronizacja MyDR przeliczają tylko bieżący i poprzedni miesiąc; starsze miesiące pozostają zamrożone w archiwum i nie są kasowane ani zerowane.
- `Odśwież teraz` jest przyrostowe (korzysta z cache). Pełne, kontrolne przeliczenie to osobna, potwierdzana akcja `Przelicz bieżący miesiąc od nowa`, obejmująca wyłącznie bieżący miesiąc i pokazująca szacowany koszt.
- Uzupełnianie historii MyDR w Raportach obejmuje najwyżej 6 miesięcy i pobiera tylko brakujące miesiące; gdy historia jest kompletna, przycisk znika i nie jest wysyłane żadne zapytanie. Okno potwierdzenia pokazuje szacowany koszt i bieżące zużycie.
- Usługi wizyt archiwalnych nie są pobierane ponownie, a przejście rozliczonej wizyty (`Zakończona`/`Zamknięta`) do `Zamknięta` lub `Archiwalna` w zamkniętych miesiącach korzysta z zapisanej kwoty. Wyjście ze stanów `Do rozliczenia`/`Oczekuje na płatność` zawsze pobiera usługi ponownie, aby korekta przy rozliczeniu nie została zamrożona w archiwum.
- Miesiąc policzony ostatni raz przed swoim końcem (np. aplikacja nie działała przez cały kolejny miesiąc) jest traktowany jako niepełny i może zostać uzupełniony z Raportów.
- Uzupełnianie historii i przeliczenie bieżącego miesiąca nie zmieniają statusu `Ostatni sukces`/`Ostatni błąd` synchronizacji dziennej (np. nie ukrywają informacji o wstrzymanym pobieraniu).
- Lista wizyt MyDR jest pobierana stronami po 500 (z bezpiecznym powrotem do 100 tylko przy jednoznacznym odrzuceniu rozmiaru i tylko do końca dnia); zmiana listy w trakcie stronicowania powoduje ponowienie w tym samym rozmiarze. Automatyczna synchronizacja listuje wizyty do wczoraj i ponawia niespójną listę najwyżej raz.
- Licznik zapytań MyDR w bieżącym miesiącu (`mydr-usage.json`) widoczny w ustawieniach i w Raportach; automatyczna synchronizacja zatrzymuje się przy 4500, a ręczne operacje odmawiają powyżej 4800 zapytań. Chwilowo nieczytelny plik licznika nie jest zerowany — zapytania do MyDR czekają na jego poprawny odczyt.
- `Przelicz bieżący miesiąc od nowa` najpierw zapisuje zmienione dane MyDR, więc szacowany koszt dotyczy konta, na którym przeliczenie się wykona.
- Access Token MyDR jest przechowywany tylko w pamięci i używany ponownie przez kolejne operacje w czasie ważności, więc Refresh Token jest wymieniany rzadziej.

## 0.9.0

- Oznaczenie `NOWA` i zielone podświetlenie są widoczne tylko w dniu (czasu polskiego), w którym faktura pojawiła się w aplikacji; następnego dnia znikają same, a wcześniej po otwarciu faktury.
- Nowa zakładka `Raporty`: wykres ostatnich miesięcy z przychodem MyDR, kosztami KSeF, dochodem i marżą, kosztami faktur od lekarzy oddzielonymi od pozostałych, wynikiem na lekarza, strukturą kosztów oraz listą dostawców z kategoriami; eksport do CSV.
- Raporty mogą jednorazowo uzupełnić historię MyDR do 12 miesięcy; starsze miesiące trafiają do lokalnego archiwum podsumowań.
- Miesiące bez pełnych danych KSeF lub MyDR są w raportach oznaczone jako `brak danych` i nie zaniżają dochodu, marży ani udziału faktur od lekarzy.
- Lista faktur KSeF obejmuje 12 miesięcy; brakująca historia jest uzupełniana bez zaległych oznaczeń `NOWA` i powiadomień.
- Dane dostępowe KSeF i MyDR są zachowywane przy aktualizacjach: zapis i odczyt ponawiają chwilowe blokady plików (np. przez antywirus po restarcie), nieczytelne poświadczenia nie są nadpisywane, zmiana tokena MyDR nie kasuje historii, a odnowiony Refresh Token jest bezpiecznie zapisywany ponownie, gdy pierwszy zapis się nie uda.
- Po chwilowym błędzie lub limicie 429 synchronizacja MyDR jest ponawiana jeszcze tego samego dnia zamiast dopiero następnego.
- Po wybudzeniu komputera ze snu terminy synchronizacji KSeF i MyDR są przeliczane od nowa.
- Lista wizyt MyDR jest pobierana tylko do dnia bieżącego i ponawiana przy niespójnej paginacji.
- Okresowe sprawdzanie dostępności aktualizacji w tle, także gdy aplikacja działa w trayu.
- Kliknięcie dymka o aktualizacji pokazuje okno z przyciskiem `Aktualizuj` zamiast otwierać fakturę z wcześniejszego powiadomienia.
- Uszkodzony plik historii MyDR jest odkładany jako kopia zamiast trwale blokować synchronizację, a chwilowy błąd odczytu nie kasuje historii ani zapisanych danych dostępowych.
- Testy uruchamiane automatycznie na Windows przy każdym wypchnięciu gałęzi i pull requeście; wydanie sprawdza spójność `Version`, `AssemblyVersion`, `FileVersion` i `InformationalVersion` z tagiem.
- Skrypty publikacji zwracają błąd i nie pozostawiają starego EXE, gdy `dotnet publish` się nie powiedzie.

## 0.8.0

- Stała kolekcja faktur zachowuje sortowanie, zaznaczenie i przewinięcie; przeczytany dokument nie przeskakuje między grupami.
- Lokalne wyszukiwanie po sprzedawcy, NIP-ie i numerach oraz filtry NOWE, korekt i waluty; suma widocznych wyników jest oddzielona od sumy miesiąca.
- Widoczne daty poprawnej synchronizacji KSeF i MyDR oraz komunikaty pustej listy.
- Postęp synchronizacji, anulowanie MyDR i kontynuacja pobierania po schowaniu ustawień.
- Dopasowanie A4 do szerokości, zoom, drukowanie, zapis PDF zgodnego z podglądem oraz eksport oryginalnego XML.
- Komunikaty XML opisują rzeczywiste ponowienie pobrania na żądanie.
- Zapamiętywanie położenia, wielkości i maksymalizacji okna oraz objaśnienie zamknięcia do traya.
- Układ dla mniejszych ekranów i skalowania Windows, przewijane ustawienia, etykiety dostępności i skróty Ctrl+F, F5, Alt+strzałki.
- Eksport PDF jest obrazem stron A4 o rozdzielczości 144 DPI, bez warstwy przeszukiwanego tekstu.

## 0.7.1

- Status płatności FA(3), płatności częściowe i rozdzielenie wartości dokumentu od salda podanego przez wystawcę.
- Niepełne kwoty i daty KSeF są odrzucane zamiast zastępowania zerami.
- Każdy fizyczny GET XML, także ponowienie po HTTP 401, rezerwuje limit API.
- Podgląd A4 mierzy rzeczywisty tekst i dzieli bardzo długie opisy bez powielania kwot.
- Ostrzeżenie o niezapisanych ustawieniach i ochrona zmian MyDR przy zapisie KSeF.
- Trwałe checkpointy stron KSeF oraz wznowienie po limicie, błędzie i restarcie.
- Testy regresyjne protokołu i układu WPF wykonywane na Windows przed wydaniem.
