"""``python -m fb_restore`` — same entry point as the ``fb-restore`` script."""

import sys

from .cli import main

if __name__ == "__main__":
    sys.exit(main())
