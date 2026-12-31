# ReFirma Invoker — Integración Web API para Firma Digital

Agente de escritorio liviano para **Windows 10 / 11 (x64)** (**SignerBridge**) que expone una **API local segura (`127.0.0.1:48915`)** para automatizar el flujo de firma digital en lote de **RENIEC ReFirma PDF 1.6** desde aplicaciones web, pausando en el modal criptográfico para que el usuario ingrese manualmente su **PIN de Firma** y devolviendo los PDFs firmados en `.zip`.

Diseñado con arquitectura modular extensible (`ISignerProvider`) para incorporar otros firmadores como **Firma Perú** o **Firma ONPE** sin cambiar el contrato de la API.

---

## Características principales

- **API REST + WebSocket local segura (`127.0.0.1:48915`):**
  - Autenticación por token (`X-Signer-Token`) persistido cifrado con **Windows DPAPI**.
  - Soporte **CORS + Private Network Access (PNA)** (`Access-Control-Allow-Private-Network: true`) para consumo desde aplicaciones web HTTPS.
  - Cola FIFO con exclusión mutua (`1` sesión de firma UI a la vez) y limpieza automática de archivos temporales.
- **Automatización robusta de ReFirma PDF 1.6:**
  - Control directo del árbol Java Swing mediante **Java Access Bridge 64-bit (`WindowsAccessBridge-64.dll`)** en hilo STA dedicado (`PerMonitorV2` DPI aware).
  - Selección de certificado por **APELLIDOS Nombres**, **FIR** o **SN (Serial)**, motivo, sello visible, nivel PAdES y coordenadas **X / Y** o grilla.
  - Monitoreo híbrido **UI + `refirma-pdf.log`** para detectar éxito, cancelación de usuario, PIN incorrecto/bloqueado o errores TSL.
- **System Tray, versión visible & Auto-actualización:**
  - Corre en la bandeja del sistema mostrando la versión activa (`ReFirma Invoker vX.Y.Z`) en el tooltip, menú contextual y endpoint `/v1/health`.
  - Verifica automáticamente nuevas versiones publicadas en **GitHub Releases** (validando checksum **SHA-256**), espera a que termine cualquier firma en curso antes de reiniciar y se reemplaza en el sitio con respaldo automático (`.bak`).
  - Incluye opción manual **Buscar actualizaciones**, copiado rápido del token, visor de logs, auto-arranque opcional y protocolo `signer-bridge://wake`.

---

## Estructura del Proyecto

```text
├── src/
│   ├── SignerBridge.Core/                 # Contratos, DPAPI, ArchiveService, JobManager
│   ├── SignerBridge.Providers.ReFirmaPdf/ # Motor JAB 64-bit, monitor híbrido y proveedor ReFirma
│   └── SignerBridge.Host/                 # System Tray + API Kestrel + seguridad CORS/PNA
├── tests/
│   ├── SignerBridge.Core.Tests/           # Pruebas unitarias y de integración (xUnit)
│   └── test-web-client.html               # Cliente web de prueba E2E
├── docs/
│   ├── web-integration-guide.md           # Documentación completa de API y campos
│   └── smoke-test-report.md               # Reporte de Fase 0 (selectores Swing JAB)
├── scripts/publish-win-x64.ps1            # Script de publicación autocontenida
└── installer/SignerBridge.iss             # Script de instalador Inno Setup
```

---

## Uso Rápido (Instalador Windows / Ejecutable Portable)

1. Descarga el instalador recomendado `ReFirmaInvoker-Setup-win-x64.exe` desde la sección **Releases** de este repositorio (también está disponible el ejecutable portable `ReFirmaInvoker-win-x64.exe`).
2. Asegúrate de tener **ReFirma PDF 1.6** instalado en el equipo Windows.
3. Ejecuta `ReFirmaInvoker-Setup-win-x64.exe` (no requiere permisos de administrador): se instalará en `%LOCALAPPDATA%\Programs\ReFirmaInvoker`, creará el acceso en el **Menú Inicio** y **Aplicaciones instaladas**, dejará activado **Iniciar con Windows** por defecto y arrancará en la bandeja del sistema.
4. Haz clic derecho sobre el ícono -> **Copiar Token de Pairing**.
5. Configura los orígenes permitidos en `appsettings.json` (`AllowedOrigins`) si tu sistema web corre en un dominio distinto a `localhost`.

Para integrar desde tu aplicación web, consulta la guía completa en [docs/web-integration-guide.md](docs/web-integration-guide.md).

---

## Compilación y Pruebas desde Código Fuente

Requiere **.NET 8 SDK** (`win-x64`):

```powershell
# Ejecutar pruebas unitarias y de integración
dotnet test SignerBridge.sln -c Release

# Publicar ejecutable único autocontenido (win-x64)
.\scripts\publish-win-x64.ps1 -SingleFile
```

---

## Despliegue de Nuevas Versiones (GitHub Actions + Auto-Actualización)

El workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) compila, ejecuta las pruebas, genera `ReFirmaInvoker-win-x64.exe`, `ReFirmaInvoker-win-x64.zip`, `ReFirmaInvoker-Setup-win-x64.exe`, `SHA256SUMS.txt` y `latest.json`, y publica el **GitHub Release** automáticamente.

Para desplegar una nueva versión a todos los agentes instalados:

```powershell
# 1. Actualizar <Version> en Directory.Build.props y hacer commit
git tag v1.2.0
git push origin main --tags
```

También puedes dispararlo manualmente desde **GitHub -> Actions -> Build & Release ReFirma Invoker -> Run workflow** indicando el número de versión (ej. `1.2.0`). Los agentes instalados detectarán la nueva publicación en su siguiente ciclo (o al pulsar **Buscar actualizaciones** en la bandeja), esperarán a que termine cualquier firma activa y se actualizarán solos.
