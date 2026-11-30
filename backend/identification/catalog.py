# SPDX-License-Identifier: GPL-3.0-or-later
"""Compare locally extracted bibliographic names and titles."""

import re

from .local import clean


def normalize(value: str) -> str:
    return re.sub(r"[\W_]+", " ", clean(value).casefold(), flags=re.UNICODE).strip()


def title_key(value: str) -> str:
    return clean(value, len(value)).casefold()
