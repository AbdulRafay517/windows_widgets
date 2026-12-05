# Windows Widgets

A collection of personal Windows widgets.
Each widget lives in its own directory with its source, configuration, documentation,
tests, and third-party license notices.

## Widgets

| Widget | Version | Description |
| --- | --- | --- |
| [lockscreen](widgets/lockscreen/README.md) | 1.0.0 | Lock screen GitHub heatmap and AI agent quota widgets |

Open a widget's README for installation, configuration, dependencies, and validation.

## Repository layout

```text
widgets/
  <widget-id>/
    README.md                 # Setup, configuration, validation
    ...                       # Widget source and assets
    tests/                    # Tests for this widget, if applicable
```

Additional assets or scripts belong alongside the widget that uses them. Add shared
tools at the repository level only when multiple widgets need them.

## Adding a widget

1. Create `widgets/<widget-id>/`.
2. Add the widget source and a README covering setup, configuration, and checks.
3. Include relevant attribution and license notices, plus tests when applicable.
4. Add a row to the catalog above.

Keep build artifacts, local secrets, and machine-specific backups out of Git.
