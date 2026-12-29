#!/bin/sh
# Gets the version of Flutter this app is made with, from Flutter's own repository.
# Usage: app/get-flutter.sh FOLDER. Then put FOLDER/bin on the PATH.
set -eu

version=3.50.4
# What that version was when the app was last tried with it. A version's name can be given to something else, this cannot.
revision=fd84ba6db81a704a5cc59ea539c3ecc244c930b3

folder=${1:?Say where Flutter is to go, for example: app/get-flutter.sh "$HOME/flutter"}
git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$version" https://github.com/flutter/flutter.git "$folder"
got=$(git -C "$folder" rev-parse HEAD)
if [ "$got" != "$revision" ]; then
  echo "Flutter $version is now $got, and this app was tried with $revision. Nothing of it was run." >&2
  exit 1
fi

# Otherwise it tells Google how it is used.
"$folder/bin/flutter" --disable-analytics
"$folder/bin/flutter" --version
