# RFID Smart Card Balance & E-Wallet System

A secure C#/.NET WPF desktop application for managing RFID-based e-wallet balances and customer records, featuring asynchronous hardware communication and transaction logic.

**Playland** is an e-wallet and payment management system designed for amusement parks and similar venues. It enables staff to read RFID cards, top up balances, process ride payments, and register customers through a modern, theme-driven desktop interface—without blocking the UI during hardware I/O.

---

## Features

### E-Wallet & Payment Management
- **Balance top-up** — Quick-load presets (100 TL, 500 TL) and manual amount entry
- **Spend / ride payments** — Predefined attractions (e.g. bumper cars, carousel, haunted house) and custom payment amounts
- **Balance limits** — Enforced maximum wallet balance of **65,000 TL**
- **Insufficient balance protection** — Transactions are rejected when spend exceeds available funds

### RFID & Mifare 1K Integration
- **SonMicro SM130** reader support over serial (UART / SPV1 protocol)
- **Secure Sector 1 storage** — Customer name (Block 4) and balance (Block 5, first 4 bytes as `Int32`)
- **Key A authentication** — Custom sector keys for Playland-issued cards
- **Card polling** — Timer-based tag detection with immediate UID display
- **Invalid card handling** — Clear feedback when authentication or sector keys do not match

### Customer Records
- **Customer registration** — Write customer name to Block 4 (max 16 ASCII characters)
- **Live card display** — UID, customer name, and current balance on a dedicated dashboard panel

### Technical Highlights
- **Asynchronous serial communication** — `TaskCompletionSource`-based command/response cycle keeps the WPF UI responsive
- **Dedicated RX reader loop** — Reliable frame parsing with checksum validation (`0xFF` header, SPV1 framing)
- **Select Tag (0x83) polling** — Synchronous tag selection suitable for desktop polling workflows
- **Auto baud-rate detection** — Fallback scan across common rates (9600–115200) when connecting
- **Snackbar notifications** — Success, warning, and error feedback for all operations

---

## Tech Stack

| Layer | Technology |
|-------|------------|
| UI | WPF (.NET 8, Windows) |
| Language | C# |
| Hardware | SonMicro SM130, Mifare Classic 1K |
| Serial I/O | `System.IO.Ports` |

---

## Project Structure

```
Playland/
├── App.xaml / App.xaml.cs          # Application entry
├── MainWindow.xaml / .xaml.cs      # Main UI & business logic
├── Services/
│   └── Sm130ProtocolService.cs     # SM130 SPV1 protocol & serial client
└── Playland.csproj
```

---

## Getting Started

### Prerequisites
- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- SonMicro SM130 (or compatible) RFID reader on a COM port
- Mifare Classic 1K cards with Sector 1 configured for the application key

### Build & Run

```bash
git clone https://github.com/Melikan/RFID-Balance-Wallet.git
cd RFID-Balance-Wallet
dotnet restore
dotnet run
```

### Hardware Setup
1. Connect the SM130 reader via USB/serial.
2. Open **Settings** (gear icon, top-right) and select the correct **COM port** and **baud rate** (default: 38400).
3. Click **Connect** — the app verifies communication and starts card polling.
4. Present a configured Mifare 1K card to the reader.

### Card Memory Layout (Sector 1)

| Block | Content |
|-------|---------|
| 4 | Customer name — 16-byte ASCII string |
| 5 | Balance — first 4 bytes as `Int32` (remaining bytes reserved) |

---

## Developer

**Melikan**

---

## License

This project is provided as-is for educational and operational use. Add a license file if you intend to distribute or open-source under specific terms.
