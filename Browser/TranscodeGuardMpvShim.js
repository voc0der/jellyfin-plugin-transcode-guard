/*
 * Transcode Guard: selects the viewer's own MPV Shim as the cast device in Jellyfin Web.
 *
 * Registered through the JavaScript Injector plugin, and only while the setting is on. It runs once
 * per sign-in or page load, and does what picking the shim in the cast menu does.
 *
 * Written in ES5 on purpose. JavaScript Injector serves every plugin's script from one file, so
 * syntax an older TV browser cannot parse would break the other scripts too.
 */
(function () {
    'use strict';

    if (window.__transcodeGuardMpvShim) {
        return;
    }

    window.__transcodeGuardMpvShim = true;

    var WEB_CLIENT = 'Jellyfin Web';
    var SHIM_CLIENT = 'Jellyfin MPV Shim';

    // Holds the user who switched away from their shim in this tab, so a reload does not undo it.
    var LEFT_SHIM_KEY = 'transcodeGuardLeftMpvShim';

    // Jellyfin Web's own "auto cast" choice.
    var AUTOCAST_KEY = 'autocastPlayerId';

    var player = null;
    var hooked = false;
    var pageShown = false;
    var busy = false;
    var checkAgain = false;
    var checkedUserId = null;
    var activeShimId = null;

    // Jellyfin Web keeps its playback manager to itself, but every part of it that follows
    // playback passes the manager to the global Events, so the first of those calls hands it over.
    function hookEvents() {
        var events = window.Events;
        if (hooked || !events || typeof events.on !== 'function' || typeof events.trigger !== 'function') {
            return;
        }

        hooked = true;
        var on = events.on;
        var trigger = events.trigger;

        function watchingOn(target) {
            capture(target);
            return on.apply(this, arguments);
        }

        function watchingTrigger(target) {
            capture(target);
            return trigger.apply(this, arguments);
        }

        function capture(target) {
            if (player || !isPlaybackManager(target)) {
                return;
            }

            player = target;

            // Another script may have wrapped these since; its wrapper then stays in place.
            if (events.on === watchingOn) {
                events.on = on;
            }

            if (events.trigger === watchingTrigger) {
                events.trigger = trigger;
            }

            on.call(events, player, 'playerchange', onPlayerChange);
            setTimeout(check, 0);
        }

        events.on = watchingOn;
        events.trigger = watchingTrigger;
    }

    function isPlaybackManager(target) {
        return !!target
            && typeof target.getTargets === 'function'
            && typeof target.getPlayerInfo === 'function'
            && typeof target.trySetActivePlayer === 'function'
            && typeof target.setDefaultPlayerActive === 'function'
            && typeof target.isPlaying === 'function';
    }

    function signedInUserId(client) {
        return client && typeof client.getCurrentUserId === 'function' && client.accessToken()
            ? client.getCurrentUserId()
            : null;
    }

    function sameText(left, right) {
        return String(left || '').toLowerCase() === String(right || '').toLowerCase();
    }

    // A phone can share the computer's public address, but its viewer is not looking at that screen.
    function isDesktop() {
        return document.documentElement.classList.contains('layout-desktop');
    }

    function check() {
        if (!player) {
            return;
        }

        var client = window.ApiClient;
        var userId = signedInUserId(client);
        if (!userId) {
            forgetUser();
            return;
        }

        if (busy) {
            checkAgain = true;
            return;
        }

        if (checkedUserId === userId) {
            return;
        }

        if (!isDesktop() || leftShimUserId() === userId || !isFree()) {
            checkedUserId = userId;
            return;
        }

        busy = true;
        findShim(client, userId).then(function (shim) {
            return shim ? select(client, userId, shim) : true;
        }).then(function (done) {
            finish(done ? userId : null);
        }, function (error) {
            console.warn('Transcode Guard: could not look for an MPV Shim', error);
            finish(userId);
        });
    }

    function finish(userId) {
        busy = false;
        checkedUserId = userId;

        if (checkAgain) {
            checkAgain = false;
            check();
        }
    }

    // Selecting another player moves whatever is playing over to it, so a browser that is already
    // playing is left alone, as is a device the viewer has already picked.
    function isFree() {
        var info = player.getPlayerInfo();
        return (!info || info.isLocalPlayer) && !player.isPlaying();
    }

    // Resolves to the one shim that is this user's and has this browser's address, or to null.
    function findShim(client, userId) {
        return client.getSessions({ ControllableByUserId: userId }).then(function (sessions) {
            var shims = sessions.filter(function (session) {
                return sameText(session.Client, SHIM_CLIENT) && sameText(session.UserId, userId);
            });
            if (!shims.length) {
                return null;
            }

            // Jellyfin Media Player and other apps run this same web UI but have a player of their
            // own. The server lists them under their own names, so they get no address here.
            return client.getSessions({ DeviceId: client.deviceId() }).then(function (own) {
                var address = own.filter(function (session) {
                    return sameText(session.Client, WEB_CLIENT) && sameText(session.UserId, userId);
                }).map(function (session) {
                    return session.RemoteEndPoint;
                })[0];
                var here = shims.filter(function (session) {
                    return address && session.RemoteEndPoint === address;
                });

                if (here.length !== 1) {
                    console.debug('Transcode Guard: ' + here.length + ' of ' + shims.length
                        + ' MPV Shims have this browser\'s address (' + address + '), so none was selected');
                    return null;
                }

                return here[0];
            });
        });
    }

    // Resolves to false when it is too early: Jellyfin Web loads its remote control support, which
    // provides the targets, shortly before it shows the first page.
    function select(client, userId, shim) {
        var ready = pageShown;
        return player.getTargets().then(function (targets) {
            var target = findTarget(targets, shim.Id);
            if (!target) {
                return ready;
            }

            var autocastId = readStorage('localStorage', AUTOCAST_KEY);
            if (autocastId && autocastId !== shim.Id && findTarget(targets, autocastId)) {
                return true;
            }

            // The viewer may have signed out or pressed play while the answers were on their way.
            if (window.ApiClient === client && signedInUserId(client) === userId && isFree()) {
                player.trySetActivePlayer(target.playerName, target);
            }

            return true;
        });
    }

    function findTarget(targets, id) {
        return targets.filter(function (target) {
            return target.id === id;
        })[0];
    }

    function onPlayerChange(event, newPlayer, newTarget) {
        var client = window.ApiClient;
        var userId = signedInUserId(client);

        if (newTarget && sameText(newTarget.appName, SHIM_CLIENT)) {
            activeShimId = newTarget.id;
            writeLeftShim(null);
            return;
        }

        var shimId = activeShimId;
        activeShimId = null;
        if (!shimId || !userId) {
            return;
        }

        // Jellyfin Web also switches back by itself when the shim closes. That was not the viewer's
        // choice, so the shim may be selected again on the next page load.
        writeLeftShim(userId);
        client.getSessions({ ControllableByUserId: userId }).then(function (sessions) {
            var stillThere = sessions.some(function (session) {
                return session.Id === shimId;
            });
            if (!stillThere && !activeShimId && leftShimUserId() === userId) {
                writeLeftShim(null);
            }
        }, function () {
            // Without an answer, assume the viewer meant it.
        });
    }

    // Jellyfin Web keeps the selected device through a sign-out, which would hand this user's shim
    // to whoever signs in next.
    function forgetUser() {
        checkedUserId = null;

        if (activeShimId) {
            activeShimId = null;
            player.setDefaultPlayerActive();
        }
    }

    function leftShimUserId() {
        return readStorage('sessionStorage', LEFT_SHIM_KEY);
    }

    function writeLeftShim(userId) {
        try {
            if (userId) {
                window.sessionStorage.setItem(LEFT_SHIM_KEY, userId);
            } else {
                window.sessionStorage.removeItem(LEFT_SHIM_KEY);
            }
        } catch (error) {
            // Storage can be blocked; a reload then selects the shim again.
        }
    }

    function readStorage(storage, key) {
        try {
            return window[storage].getItem(key);
        } catch (error) {
            return null;
        }
    }

    hookEvents();

    document.addEventListener('viewshow', function () {
        pageShown = true;
        hookEvents();
        check();
    });
})();
