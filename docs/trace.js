// python scripts/demo.py --record
const trace = {
  "create": {
    "elapsedMs": 45,
    "version": 1,
    "replayed": true
  },
  "advance": {
    "elapsedMs": 110,
    "version": 2,
    "conflict": "stale_version"
  },
  "attempts": [
    {
      "elapsedMs": 306,
      "number": 1,
      "state": "pending",
      "error": "http_503"
    },
    {
      "elapsedMs": 1334,
      "number": 2,
      "state": "pending",
      "error": "http_503"
    },
    {
      "elapsedMs": 3599,
      "number": 3,
      "state": "pending",
      "error": "http_503"
    },
    {
      "elapsedMs": 7857,
      "number": 4,
      "state": "dead",
      "error": "http_503"
    }
  ],
  "blocked": {
    "elapsedMs": 7862,
    "version": 2,
    "state": "pending",
    "attempts": 0
  },
  "restart": {
    "elapsedMs": 8522
  },
  "delivered": {
    "elapsedMs": 8750,
    "calls": [
      5,
      1
    ]
  }
};
