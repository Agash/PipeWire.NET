# The PipeWire the daemon tests run against on a machine whose own is older than the one the bindings are generated
# from: Debian testing follows PipeWire's releases within days.
#
#   docker build --pull --build-arg USER_ID=$(id -u) -t pipewire-session eng/session
#   docker run --rm --cap-add SYS_PTRACE -v "$HOME:$HOME" -e HOME -w "$PWD" pipewire-session dotnet run eng/Session.cs -- …
FROM debian:testing
ARG USER_ID=1000
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        pipewire wireplumber pipewire-bin dbus elfutils ca-certificates procps kmod libicu-dev libssl3t64 \
        gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-pipewire \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --uid "$USER_ID" --create-home session
USER session
