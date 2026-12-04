# Historia zmian

## 0.9.1

### Wygląd i Raporty

- Nagłówek z wyborem miesiąca, sumą faktur, obrotem MyDR i przyciskiem odświeżania jest częścią zakładki `Faktury`. Zakładka `Raporty` ma własny wybór miesiąca (strzałki, kliknięcie wykresu, Alt+strzałki), który nie zmienia miesiąca listy faktur.
- Raporty pokazują 3 albo 6 ostatnich miesięcy, licząc od bieżącego. Zapisany wcześniej okres 12 miesięcy zmienia się na 6.
- W wykresie przychodów i kosztów koszty są pokazane w stosie według kategorii — Lekarze, Materiały medyczne, Lokal i media (prąd, gaz, wynajem, czynsz…), Usługi zewnętrzne, Pozostałe — oraz jako osobny, kreskowany segment `Koszty własne`. Przychód pozostaje osobnym zielonym słupkiem, a dochód linią.
- Wspólna paleta przyjazna dla daltonistów w wykresie, legendzie i karcie `Struktura kosztów`. Kliknięcie elementu legendy (także z klawiatury) ukrywa lub pokazuje segment kosztów, a skala się przelicza. Podpowiedź miesiąca pokazuje przychód, koszty każdej kategorii, koszty razem i dochód.
- Nowa karta `Koszty własne (spoza KSeF)` do dodawania, edycji i usuwania kosztów nieobecnych w fakturach KSeF (ZUS i składki, podatki, wynagrodzenia, leasing i raty, inne) — jednorazowych albo powtarzanych co miesiąc, z opcjonalnym miesiącem końcowym. Usuwanie kosztu powtarzanego pozwala zakończyć go od wybranego miesiąca albo usunąć wszystkie wystąpienia.
- Koszty własne są wliczane do kosztów, dochodu, marży, podsumowań okresu i eksportu CSV (osobne kolumny dla każdego rodzaju i suma). Są zapisywane w `manual-costs.json` z kopią zapasową, więc aktualizacje ich nie usuwają; uszkodzony plik jest odkładany jako kopia, a nie nadpisywany.
- Kwoty kosztów własnych można wpisywać jako `1 800,50`, `1800.50`, `1.800` albo `2.500 zł`; niejednoznaczny zapis typu `12,300` jest odrzucany z podpowiedzią.
- Automatycznie rozpoznawane są usługi zewnętrzne (biuro rachunkowe, kancelaria, utylizacja odpadów, sprzątanie, dezynfekcja, dezynsekcja i deratyzacja jako usługa, medycyna pracy, kurierzy, informatyka i inne) oraz dostawcy materiałów medycznych, opatrunków i środków dezynfekcyjnych.
- Obrót MyDR w nagłówku, podziale na lekarzy i powiadomieniach jest zawsze w polskim formacie kwot (`24 310,00 PLN`).

### Mniej zapytań do MyDR

- Przy ok. 550 wizytach miesięcznie zużycie API MyDR spada szacunkowo z ok. 6 500–9 000 do ok. 900–1 300 zapytań miesięcznie (bezpłatny pakiet: mniej niż 5000).
- Codzienna i ręczna synchronizacja przeliczają tylko bieżący i poprzedni miesiąc; starsze miesiące pozostają w archiwum i nie są kasowane ani zerowane. Miesiąc policzony ostatni raz przed swoim końcem jest traktowany jako niepełny i można go uzupełnić z Raportów.
- `Odśwież teraz` jest przyrostowe. Pełne przeliczenie to osobna, potwierdzana akcja `Przelicz bieżący miesiąc od nowa`, obejmująca tylko bieżący miesiąc i pokazująca szacowany koszt.
- Uzupełnianie historii MyDR obejmuje najwyżej 6 miesięcy i tylko brakujące miesiące; gdy historia jest kompletna, przycisk znika i nie jest wysyłane żadne zapytanie. Gdy po pobraniu listy wizyt dokładny koszt wyraźnie przekracza potwierdzony szacunek, aplikacja pyta ponownie.
- Usługi wizyt archiwalnych nie są pobierane ponownie, a rozliczone wizyty z zamkniętych miesięcy przy zmianie stanu korzystają z zapisanej kwoty.
- Lista wizyt jest pobierana stronami po 500 (z bezpiecznym powrotem do 100); automatyczna synchronizacja listuje wizyty do wczoraj. Access Token jest używany ponownie w czasie ważności (tylko w pamięci), więc Refresh Token jest wymieniany rzadziej.
- Licznik zapytań MyDR w bieżącym miesiącu (`mydr-usage.json`) jest widoczny w ustawieniach i w Raportach. Automatyczna synchronizacja zatrzymuje się przy 4500 zapytań, a ręczne operacje odmawiają powyżej 4800. Gdy pliku licznika nie da się odczytać albo zapisać, zapytania czekają, aby licznik nigdy nie był zaniżony.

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
