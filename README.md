# UltraRemote (UltraViewer-Style Remote Desktop)

A .NET 10 Windows remote desktop & support application with an internet-ready WebSocket Relay Server.

## Project Structure

- **`RelayServer/`** — ASP.NET Core (.NET 10) WebSocket signaling & relay server:
  - Assigns each connected client a unique 9-digit **Session ID**
  - Authenticates partner connections using **ID + Password**
  - Relays compressed screen frames and mouse/keyboard events between Controller and Host
- **`UltraRemote.Client/`** — C# WPF (.NET 10) Windows desktop app:
  - **Allow Remote Control**: Displays Your ID, Password (editable or refreshable), and active viewer status with **Stop Sharing**
  - **Control Remote Computer**: Connect to a partner by ID + Password
  - **Screen Streaming**: Win32 GDI capture + JPEG compression (`ScreenCaptureService`)
  - **Remote Control**: Win32 `SendInput` mouse & keyboard injection (`InputInjector`)

## How to Run Locally

1. **Start the Relay Server** (listens on port `5050` by default):
   ```powershell
   dotnet run --project ultraviewer_clone/RelayServer/RelayServer.csproj
   ```
   Verify it is running at `http://localhost:5050/`.

2. **Start two instances of the Desktop Client** (or run on two different PCs):
   ```powershell
   dotnet run --project ultraviewer_clone/UltraRemote.Client/UltraRemote.Client.csproj
   ```

3. **Connect**:
   - Copy **Your ID** and **Password** from the host window.
   - Enter them under **Control Remote Computer** on the controller window and click **Connect to Partner**.

## Deploying Over the Internet

1. Host `RelayServer` on a cloud VM / VPS / container behind HTTPS/TLS (e.g., Nginx, Caddy, Azure, or Fly.io) so clients connect via `wss://your-domain.com/ws`.
2. In `UltraRemote.Client`, update the **Relay** box in the top bar to `wss://your-domain.com/ws` and click **Reconnect**.
