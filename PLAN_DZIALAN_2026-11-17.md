# OpenFill — plan działań (2026-11-17)

Status: W TOKU. Właściciel prac: czat ChatGPT rozwijający OpenFill. Komputer: PBOX1.

## Zasada organizacyjna (zatwierdzona przez użytkownika)
Każdy projekt/czat wykonawczy musi mieć aktualny PLAN_DZIALAN.md w swoim folderze roboczym na dysku. Plan obejmuje zadania, priorytety, status, wyniki testów i daty wdrożeń. Aktualizować po każdym istotnym kroku; nie zastępować samej odpowiedzią w czacie. Do centralnego rejestru Dobrych Praktyk dopisać tę regułę, kiedy jego MCP będzie dostępny (nie udawać zapisu).

## P0 — wydanie produkcyjne 1.66
1. [ ] Zweryfikować produkcyjną wersję OpenFill na PBOX1, port MCP, proces i logi. Poprzednie potwierdzone wydanie: 1.65 (17.11, 17:49).
2. [ ] Zweryfikować w kodzie komunikaty MCP v1.1: initialize instructions oraz opis openfill_start_task; porównać z dokumentem źródłowym.
3. [ ] Zweryfikować poprawkę: obowiązkowy komentarz przy każdym wywołaniu narzędzia Luny, w tym finish.
4. [ ] Zbudować Release 1.66 i uruchomić testy automatyczne.
5. [ ] Wykonać backup wersji LIVE i kontrolowane wdrożenie 1.66 na PBOX1.
6. [ ] Test produkcyjny: wersja/build na ekranie, MCP initialize, opis narzędzia, wykonanie zadania, log komentarzy i wyników, brak regresji.

## P0 — JEV, fałszywe odrzucenia
7. [x] Test diagnostyczny rzeczywistego JEV: 8 poprawnych zaakceptowanych (p 0.00–0.30), 2 nadmiarowe odrzucone (p 0.99–1.00). Wynik: artifacts/jev-v11-false-positive-20261117/results.txt. To NIE był test niezależnych czatów.
8. [ ] Wygenerować autentyczne polecenia przez niezależne czaty po odczycie nowej instrukcji MCP v1.1; nie redagować ich ręcznie przed JEV.
9. [ ] Zmierzyć false positives (priorytet), w tym poprawne polecenia graniczne i logowanie; zapisać dokładne teksty, decyzje, score i uzasadnienia.
10. [ ] Sprawdzić, czy każde odrzucenie JEV zapisuje się w logach i czy można je później znaleźć; nie logować sekretów jawnie.
11. [ ] Jeżeli fałszywe odrzucenia wystąpią, poprawić komunikaty MCP lub politykę po analizie, przeprowadzić regresję; nie zmieniać progu 0.85 bez uzgodnienia.

## P1 — obserwacja
12. [ ] Utrzymać czytelny rejestr błędów, odmów i fałszywych alarmów oraz okresowo przeglądać wyniki.
13. [ ] Zaktualizować niniejszy plan o faktyczne rezultaty, daty i ścieżki logów; przekazać krótkie podsumowanie.

## Blokery
- LC MultiHost PBOX1 zwrócił UNAVAILABLE 17.11.2026. Desktop Commander PBOX1 zgłasza online, ale pierwsza próba wykonania polecenia nie zwróciła jeszcze wyniku.
- Centralne MCP Dobre Praktyki / FaultHarbor nie jest widoczne na liście dostępnych narzędzi tego czatu. Zasada pozostaje do zapisania centralnie.

## Wydanie 1.66 - zgodnosc klientow MCP
- [x] 715d18b (origin/docs/self-chat-platform-20261118) zastosowano w aktualnych zrodlach PBOX1. Sprawdzono 20 definicji, oznaczono 5 openfill_self_chat_*.
- [ ] Przy wdrozeniu sprawdzic tools/list: kazde udostepnione openfill_self_chat_* ma informacje o ChatGPT i niepotwierdzonej obsludze Claude. Sprawdzic rowniez pozostalosc 15 opisow pod katem przypadkowego oznaczenia.
