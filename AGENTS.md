



## Obowiązkowe minimalne testy przed produkcją (zatwierdzone 2026-11-17)

„Takie testy muszą być. No chociaż minimalne, nie muszą być rozbudowane, ale chociaż minimalne.”

Każda zmiana kodu lub konfiguracji przed wdrożeniem produkcyjnym wymaga co najmniej jednego rzeczywistego testu funkcjonalnego zmienianego zachowania, w środowisku testowym, i sprawdzenia wyniku. Sama kompilacja nie jest testem funkcjonalnym. Jeżeli test nie przeszedł, popraw błąd i ponów test. Powtarzaj cykl naprawa → test → naprawa → test aż do uzyskania pozytywnego wyniku. Nie kończ pracy na zgłoszeniu nieudanego testu ani nie przekazuj użytkownikowi niedokończonej zmiany jako gotowej. Wdrożenie produkcyjne dopiero po pozytywnym teście. Zakres testów ma być proporcjonalny do zmiany.

<!-- OPTIONAL-REGISTRIES-20261120 -->
## Pomocnicze rejestry — użycie dobrowolne

FaultHarbor służy do dobrowolnego zgłaszania błędów i wyszukiwania wcześniejszych incydentów. Możesz go użyć, gdy pomaga w konkretnym zadaniu lub użytkownik o to prosi. Nie jest warunkiem rozpoczęcia, kontynuowania ani zakończenia pracy; sam błąd nie nakłada obowiązku zgłoszenia.

Nie uruchamiaj ani nie podłączaj FaultHarbor automatycznie. Nie proś o dostęp lub zgodę wyłącznie dla pomocniczego zgłoszenia. Przy braku dostępu, żądaniu zatwierdzenia, odmowie albo zakazie użytkownika pomiń tę czynność i kontynuuj główne zadanie. Nie przechodź automatycznie do innego węzła, HTTP, CLI ani kolejki.

Zatwierdzone dobre praktyki można odczytać z odpowiednich opublikowanych plików lokalnych lub GitHub: https://github.com/Pawel-BoOssko/dobre-praktyki (wypowiedzi/). MCP jest opcjonalny. Nie odpytuj rejestru przy każdym zadaniu i nie łącz odczytu zasad z obowiązkowym sprawdzaniem błędów. Nowe praktyki zapisuj wyłącznie po wyraźnej zgodzie użytkownika, dosłownie, bez rejestru oczekujących.
<!-- END-OPTIONAL-REGISTRIES-20261120 -->
