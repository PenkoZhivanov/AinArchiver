# AIN Console

AIN Console v3 е архиватор за .NET 10 в отделна папка за разработка. Запазва solid формата v2, увеличава Fast търсенето на LZ77 съвпадения от 16 на 32 кандидата и добавя еднопозиционно lazy parsing. При lazy parsing парсерът пропуска кратко съвпадение, ако следващият байт започва значително по-дълго; запазва стария вариант, когато той дава по-малък Huffman payload. Форматът на архива не се променя и v3 архивите остават четими от v2.

## Изграждане и проверки

```powershell
./build.ps1
dotnet run --project 'ain console.Benchmarks\ain console.Benchmarks.csproj'
```

`build.ps1` defaults to a Release build, restores each project, prebuilds the core library, builds the full solution with its MSBuild reference-graph workaround, and runs the dependency-free test harness. Use `./build.ps1 -Configuration Debug` for a Debug build.

## Команди

```text
create <archive> [--profile fast|balanced|maximum] [--block-size 256k|1m|4m] [--experimental-ans] <file-or-directory>...
list <archive>
test <archive>
extract <archive> <destination-directory>
```

Размерът на solid групата по подразбиране следва профила: Fast = 256 KiB, Balanced = 1 MiB, Maximum = 4 MiB. `--block-size` го задава отделно. Всяка група може да обхваща граница между файлове. Fast използва жаден LZ77 парсер; Balanced и Maximum могат да използват optimal parsing. Енкодерът сравнява raw, LZ77 и Huffman(LZ77); `--experimental-ans` добавя ANS(LZ77) към кандидатите.

Примери:

```powershell
dotnet run --project 'ain console\ain console.csproj' -- create backup.ainc .\Documents --profile balanced
dotnet run --project 'ain console\ain console.csproj' -- create backup.ainc .\Documents --block-size 4m --experimental-ans
dotnet run --project 'ain console\ain console.csproj' -- list backup.ainc
dotnet run --project 'ain console\ain console.csproj' -- test backup.ainc
dotnet run --project 'ain console\ain console.csproj' -- extract backup.ainc .\restored
```

## Формат и граници

Текущият бинарен layout, codec ID и профили са описани в [ARCHITECTURE.md](ARCHITECTURE.md). Архивите съдържат CRC-32C за индекса и всеки декодиран блок. Това открива случайна повреда, но не осигурява криптографска автентикация. Извличането първо валидира целия архив, после записва файловете през временни файлове; абсолютни, traversal, дублирани, не-NFC и Windows-несъвместими пътища се отказват.

Текущите защитни лимити са до 100 000 файла, 4 096 UTF-8 байта на път, 1 TiB на файл и 4 TiB общ разархивиран размер. Реализацията е в разработка и бинарният формат може да се промени преди стабилно издание. Началните synthetic измервания са в [BENCHMARKS.md](BENCHMARKS.md).
